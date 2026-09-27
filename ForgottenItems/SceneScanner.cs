using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ForgottenItems
{
    // Что нашлось в сценах карт
    internal sealed class SceneScan
    {
        public readonly HashSet<string> Guids = new HashSet<string>();   // все GUID (32 hex), упомянутые в сценах
        public readonly HashSet<string> OnDisk = new HashSet<string>();  // имена сцен на диске, в нижнем регистре
        public int Read;
        public int Errors;
        public string FirstError;
    }

    // Читает бандлы сцен (Bundles\*.scenes) и собирает все GUID, на которые они ссылаются, — так видно,
    // стоит ли сундук или NPC хоть на одной карте. То же делает scan_scenes в tools/build_items_list.py;
    // менять вместе.
    //
    // Бандл — UnityFS со сжатием LZ4. Сцена ссылается на блюпринт строкой GUID, поэтому после
    // распаковки блоков её видно простым поиском: разбирать сериализацию Unity не нужно, а грузить
    // сцены через AssetBundle — тем более (десятки секунд и гигабайты на каждую карту).
    // Работает в фоновом потоке и потоково, блок за блоком: бандл целиком в память не поднимается.
    internal static class SceneScanner
    {
        // _static и _light — графика: проверено, GUID блюпринтов в них нет, а весят они 9 ГБ
        private static readonly string[] SkipSuffixes = { "_static", "_light" };

        private static Task<SceneScan> _task;

        public static void Start(string bundlesFolder)
        {
            _task = Task.Run(() => Scan(bundlesFolder));
        }

        public static bool Loading => _task != null && !_task.IsCompleted;

        // null — скан не удался целиком (нет папки и т. п.); тогда всё считается расставленным, как раньше
        public static SceneScan Result => _task != null && _task.Status == TaskStatus.RanToCompletion ? _task.Result : null;

        public static string Error => _task?.Exception?.GetBaseException().Message;

        private static SceneScan Scan(string folder)
        {
            var result = new SceneScan();
            var files = Directory.GetFiles(folder, "*.scenes");
            foreach (var f in files)
                result.OnDisk.Add(Path.GetFileNameWithoutExtension(f).ToLowerInvariant());

            var todo = files.Where(f => !SkipSuffixes.Any(s =>
                Path.GetFileNameWithoutExtension(f).EndsWith(s, StringComparison.OrdinalIgnoreCase))).ToArray();

            // Пара потоков — чтобы не отнимать у игры все ядра; быстрее всё равно не выйдет, упирается в диск
            Parallel.ForEach(todo, new ParallelOptions { MaxDegreeOfParallelism = 2 },
                () => new HashSet<string>(),
                (file, _, local) =>
                {
                    try
                    {
                        var collector = new GuidCollector(local);
                        UnityFs.ReadBlocks(file, collector.Feed);
                        collector.Finish();
                        lock (result) result.Read++;
                    }
                    catch (Exception ex)
                    {
                        lock (result)
                        {
                            result.Errors++;
                            if (result.FirstError == null) result.FirstError = Path.GetFileName(file) + ": " + ex.Message;
                        }
                    }
                    return local;
                },
                local => { lock (result) result.Guids.UnionWith(local); });
            return result;
        }

        // Ищет ровно 32 hex-символа подряд — GUID блюпринта (длиннее — уже не GUID, а, например, хэш).
        // Данные приходят блоками, и GUID может лечь на границу, поэтому последние 32 символа
        // держатся в кольцевом буфере, а длина текущей серии переживает переход между блоками.
        private sealed class GuidCollector
        {
            private readonly HashSet<string> _into;
            private readonly char[] _ring = new char[32];
            private int _pos;
            private int _run;

            public GuidCollector(HashSet<string> into)
            {
                _into = into;
            }

            public void Feed(byte[] data, int length)
            {
                for (int i = 0; i < length; i++)
                {
                    var c = data[i];
                    if ((c >= (byte)'0' && c <= (byte)'9') || (c >= (byte)'a' && c <= (byte)'f'))
                    {
                        _ring[_pos] = (char)c;
                        _pos = (_pos + 1) & 31;
                        _run++;
                        continue;
                    }
                    Finish();
                }
            }

            public void Finish()
            {
                if (_run == 32)
                {
                    var chars = new char[32];
                    for (int k = 0; k < 32; k++) chars[k] = _ring[(_pos + k) & 31];
                    _into.Add(new string(chars));
                }
                _run = 0;
            }
        }
    }

    // Минимальный читатель UnityFS: заголовок, таблица блоков, распаковка блоков по очереди.
    // Файлы внутри бандла не разбираются — нужен только поток байтов.
    internal static class UnityFs
    {
        public static void ReadBlocks(string path, Action<byte[], int> onBlock)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
            {
                var head = new byte[(int)Math.Min(fs.Length, 1024)];
                ReadExactly(fs, head, head.Length);
                if (head.Length < 8 || Encoding.ASCII.GetString(head, 0, 7) != "UnityFS")
                    throw new InvalidDataException("не UnityFS");

                int i = 8;
                var version = ReadU32(head, i); i += 4;
                i = Array.IndexOf(head, (byte)0, i) + 1; // версия формата
                i = Array.IndexOf(head, (byte)0, i) + 1; // версия Unity
                i += 8;                                   // размер файла
                var infoPacked = (int)ReadU32(head, i);
                var infoSize = (int)ReadU32(head, i + 4);
                var flags = ReadU32(head, i + 8);
                i += 12;
                if (version >= 7) i = Align16(i);

                var packedInfo = new byte[infoPacked];
                if ((flags & 0x80) != 0) // таблица блоков в конце файла
                {
                    fs.Position = fs.Length - infoPacked;
                    ReadExactly(fs, packedInfo, infoPacked);
                }
                else
                {
                    fs.Position = i;
                    ReadExactly(fs, packedInfo, infoPacked);
                    i += infoPacked;
                }
                var info = new byte[infoSize];
                Unpack(packedInfo, infoPacked, info, infoSize, flags & 0x3F);
                if ((flags & 0x200) != 0) i = Align16(i);

                int count = (int)ReadU32(info, 16);
                var blocks = new (int size, int packed, uint flags)[count];
                for (int k = 0, j = 20; k < count; k++, j += 10)
                    blocks[k] = ((int)ReadU32(info, j), (int)ReadU32(info, j + 4), (uint)((info[j + 8] << 8) | info[j + 9]));
                if (count == 0) return;

                var packedBuf = new byte[blocks.Max(bl => bl.packed)];
                var plainBuf = new byte[blocks.Max(bl => bl.size)];
                fs.Position = i;
                foreach (var (size, packed, blockFlags) in blocks)
                {
                    ReadExactly(fs, packedBuf, packed);
                    Unpack(packedBuf, packed, plainBuf, size, blockFlags & 0x3F);
                    onBlock(plainBuf, size);
                }
            }
        }

        private static void Unpack(byte[] src, int length, byte[] dst, int size, uint compression)
        {
            switch (compression)
            {
                case 0:
                    Buffer.BlockCopy(src, 0, dst, 0, size);
                    break;
                case 2: // LZ4
                case 3: // LZ4HC — формат блока тот же
                    Lz4.Decode(src, length, dst, size);
                    break;
                default:
                    throw new InvalidDataException($"сжатие {compression} не поддерживается");
            }
        }

        private static void ReadExactly(Stream s, byte[] buffer, int count)
        {
            int done = 0;
            while (done < count)
            {
                int n = s.Read(buffer, done, count - done);
                if (n <= 0) throw new EndOfStreamException();
                done += n;
            }
        }

        private static uint ReadU32(byte[] b, int i) => (uint)((b[i] << 24) | (b[i + 1] << 16) | (b[i + 2] << 8) | b[i + 3]);

        private static int Align16(int i) => (i + 15) / 16 * 16;
    }

    // Распаковка одного LZ4-блока (формат block, без кадров LZ4 Frame)
    internal static class Lz4
    {
        public static void Decode(byte[] src, int srcLength, byte[] dst, int dstLength)
        {
            int s = 0, d = 0;
            while (s < srcLength)
            {
                int token = src[s++];

                int literals = token >> 4;
                if (literals == 15)
                {
                    int add;
                    do { add = src[s++]; literals += add; } while (add == 255);
                }
                Buffer.BlockCopy(src, s, dst, d, literals);
                s += literals;
                d += literals;
                if (s >= srcLength) break; // последняя последовательность — только литералы

                int offset = src[s] | (src[s + 1] << 8);
                s += 2;
                int match = token & 15;
                if (match == 15)
                {
                    int add;
                    do { add = src[s++]; match += add; } while (add == 255);
                }
                match += 4;

                int from = d - offset;
                if (offset < 1 || from < 0) throw new InvalidDataException("битое смещение LZ4");
                if (offset >= match)
                {
                    Buffer.BlockCopy(dst, from, dst, d, match);
                    d += match;
                }
                else
                {
                    // Перекрывающееся копирование (повтор короткого узора) — только побайтно
                    for (int k = 0; k < match; k++) dst[d++] = dst[from++];
                }
            }
            if (d != dstLength) throw new InvalidDataException($"LZ4: распаковано {d} байт вместо {dstLength}");
        }
    }
}
