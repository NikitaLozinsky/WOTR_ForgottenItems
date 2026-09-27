using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using Kingmaker.Blueprints;
using Kingmaker.Blueprints.Area;
using Kingmaker.Blueprints.Items;
using Kingmaker.Blueprints.Root;
using Kingmaker.BundlesLoading;

namespace ForgottenItems
{
    // Результат последнего скана — то, что показывается в окне мода
    internal sealed class ScanResult
    {
        public string ReportPath;
        public string Warning;
        public List<KeyValuePair<Verdict, int>> CountsByVerdict;
        public List<ItemRecord> Preview;
    }

    // Сканер работает как конечный автомат: каждый кадр выполняет кусочек текущего этапа.
    // Этапы: собрать GUID всех блюпринтов → загрузить их → обойти каждый в поисках ссылок →
    // дождаться английского пакета локализации (он грузится в фоне с самого начала) → записать отчёт.
    internal sealed class Scanner
    {
        private enum Phase { Idle, CollectGuids, LoadBlueprints, ScanReferences, WaitBackground, BuildReport, Done, Failed }

        // Сколько миллисекунд за кадр можно тратить на скан.
        // Больше — скан быстрее, но игра сильнее подтормаживает.
        private const double FrameBudgetMs = 30;

        private readonly string _modPath;
        private readonly ReferenceWalker _walker = new ReferenceWalker();

        private Phase _phase = Phase.Idle;
        private List<BlueprintGuid> _guids;
        private List<SimpleBlueprint> _loaded;
        private Dictionary<string, ItemRecord> _items;   // все предметы игры: GUID → запись (отбор — при записи отчёта)
        private HashSet<string> _dungeonLoots;           // GUID всех BlueprintDungeonLoot — чтобы опознать живые пулы
        private HashSet<string> _startPresets;           // пресеты, с которых начинают игру: старт кампании и новая игра
        private ScanFacts _facts;
        private int _cursor;
        private int _loadErrors;
        private int _walkErrors;
        private Stopwatch _total;

        public bool OnlyEquipment = true;
        public bool OnlyUnique = true;

        public string Status { get; private set; } = "не запускалось";
        public float PhaseProgress { get; private set; }
        public ScanResult LastResult { get; private set; }

        public bool IsRunning => _phase != Phase.Idle && _phase != Phase.Done && _phase != Phase.Failed;

        public Scanner(string modPath)
        {
            _modPath = modPath;
        }

        public void Start()
        {
            if (IsRunning) return;
            _guids = null;
            _loaded = new List<SimpleBlueprint>();
            _items = new Dictionary<string, ItemRecord>();
            _dungeonLoots = new HashSet<string>();
            _startPresets = new HashSet<string>();
            _facts = new ScanFacts();
            _cursor = 0;
            _loadErrors = 0;
            _walkErrors = 0;
            _total = Stopwatch.StartNew();
            LastResult = null;
            // Пути берём здесь, в главном потоке: Unity не даёт трогать Application из фонового.
            // Английский пакет и сцены читаются в фоне всё время, пока грузятся и обходятся блюпринты.
            Names.StartLoadingEnglish(UnityEngine.Application.streamingAssetsPath);
            SceneScanner.Start(BundlesFolder());
            SetPhase(Phase.CollectGuids, "сбор списка блюпринтов...");
        }

        // Папка бандлов — как её видит сама игра: по умолчанию «Bundles» рядом с Wrath_Data,
        // но BuildModeUtility может её переопределить
        private static string BundlesFolder()
        {
            var folder = AssetBundleNames.GetBundlesFolder();
            return Path.IsPathRooted(folder)
                ? folder
                : Path.Combine(Path.GetDirectoryName(UnityEngine.Application.dataPath) ?? "", folder);
        }

        private void AddStartPreset(SimpleBlueprint preset)
        {
            var g = preset == null ? null : Guids.Normalize(preset.AssetGuid.ToString());
            if (g != null) _startPresets.Add(g);
        }

        public void Cancel()
        {
            if (!IsRunning) return;
            _phase = Phase.Idle;
            Status = "отменено";
            FreeWorkingData();
        }

        public void Tick()
        {
            if (!IsRunning) return;
            var frame = Stopwatch.StartNew();
            try
            {
                switch (_phase)
                {
                    case Phase.CollectGuids: CollectGuids(); break;
                    case Phase.LoadBlueprints: LoadBlueprints(frame); break;
                    case Phase.ScanReferences: ScanReferences(frame); break;
                    case Phase.WaitBackground: WaitBackground(); break;
                    case Phase.BuildReport: BuildReport(); break;
                }
            }
            catch (Exception ex)
            {
                _phase = Phase.Failed;
                Status = "ошибка: " + ex.Message + " (подробности в логе UMM)";
                Main.Log.Error(ex.ToString());
                FreeWorkingData();
            }
        }

        // ---------- Этап 1: список всех GUID ----------

        private void CollectGuids()
        {
            var cache = ResourcesLibrary.BlueprintsCache;
            if (cache == null)
                throw new InvalidOperationException("кэш блюпринтов ещё не создан — дождитесь главного меню");

            // m_LoadedBlueprints — приватный словарь «GUID → запись кэша», в нём перечислены ВСЕ блюпринты игры.
            // Берём через рефлексию только ключи, чтобы не зависеть от приватного типа значений.
            // ПРОВЕРИТЬ в декомпиляции: имя поля в классе BlueprintsCache.
            var field = cache.GetType().GetField("m_LoadedBlueprints",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (field == null)
                throw new MissingFieldException(cache.GetType().FullName, "m_LoadedBlueprints");
            if (!(field.GetValue(cache) is IDictionary dict))
                throw new InvalidOperationException("m_LoadedBlueprints оказался не словарём");

            // Копируем ключи сразу целиком: при загрузке блюпринтов словарь меняется,
            // и перебор «вживую» упал бы с ошибкой «коллекция была изменена».
            _guids = new List<BlueprintGuid>(dict.Count);
            foreach (var key in dict.Keys)
                if (key is BlueprintGuid g) _guids.Add(g);

            Main.Log.Log($"Найдено GUID блюпринтов: {_guids.Count}");
            SetPhase(Phase.LoadBlueprints, "загрузка блюпринтов...");
        }

        // ---------- Этап 2: загрузка ----------

        private void LoadBlueprints(Stopwatch frame)
        {
            while (_cursor < _guids.Count && frame.Elapsed.TotalMilliseconds < FrameBudgetMs)
            {
                var guid = _guids[_cursor++];
                try
                {
                    var bp = ResourcesLibrary.TryGetBlueprint(guid);
                    if (bp == null) continue;
                    _loaded.Add(bp);
                    // Отслеживаем все предметы, а не только попадающие в отчёт: вердикт предмета
                    // может зависеть от другого (двойное оружие, полиморф из скрытого предмета)
                    if (bp is BlueprintItem item)
                    {
                        var rec = new ItemRecord(item);
                        if (rec.Guid != null) _items[rec.Guid] = rec;
                    }
                    else if (bp.GetType().Name == Classifier.DungeonLootType)
                    {
                        var g = Guids.Normalize(bp.AssetGuid.ToString());
                        if (g != null) _dungeonLoots.Add(g);
                    }
                    else if (bp is BlueprintCampaign campaign)
                    {
                        AddStartPreset(campaign.StartGamePreset);
                    }
                    else if (bp is BlueprintRoot root)
                    {
                        AddStartPreset(root.NewGamePreset);
                    }
                    else if (bp is BlueprintAreaPart area)
                    {
                        // Сцена локации — чтобы отличить «сундук не стоит на карте» от «сцены DLC не установлены»
                        var scene = area.DynamicScene?.SceneName;
                        var g = Guids.Normalize(bp.AssetGuid.ToString());
                        if (g != null && !string.IsNullOrEmpty(scene)) _facts.AreaScene[g] = scene;
                    }
                }
                catch (Exception ex)
                {
                    if (_loadErrors++ < 20) Main.Log.Warning($"Не удалось загрузить {guid}: {ex.Message}");
                }
            }

            PhaseProgress = (float)_cursor / Math.Max(1, _guids.Count);
            Status = $"загрузка блюпринтов: {_cursor}/{_guids.Count}";

            if (_cursor < _guids.Count) return;

            Main.Log.Log($"Загружено: {_loaded.Count}, ошибок загрузки: {_loadErrors}, предметов: {_items.Count}");
            _guids = null;
            _cursor = 0;
            SetPhase(Phase.ScanReferences, "поиск ссылок...");
        }

        // ---------- Этап 3: обход ссылок ----------

        private void ScanReferences(Stopwatch frame)
        {
            while (_cursor < _loaded.Count && frame.Elapsed.TotalMilliseconds < FrameBudgetMs)
            {
                var referrer = _loaded[_cursor++];
                var referrerGuid = Guids.Normalize(referrer.AssetGuid.ToString());
                var referrerType = referrer.GetType().Name;
                // Живая ссылка — та, что работает в обычной игре: не тест, не автотест QA и не отладочный
                // пресет зоны. Пресет применяется целиком (спутники, персонаж, вещи), только когда с него
                // начинают игру, а m_DefaultPreset локации — отладочный «прыжок в локацию». Правило то же,
                // что is_live_referrer в скрипте.
                var live = !Names.IsTestName(referrer.name) && !Classifier.TestTypes.Contains(referrerType)
                           && !(referrer is BlueprintAreaPreset && !_startPresets.Contains(referrerGuid));
                var referrerIsItem = referrer is BlueprintItem;
                var referrerIsUnit = referrerType == "BlueprintUnit";
                var referrerIsLoot = referrerType == "BlueprintLoot";
                try
                {
                    _walker.Collect(referrer, (guid, owner, path) =>
                    {
                        if (guid == referrerGuid) return; // ссылка на самого себя не в счёт

                        if (referrerIsLoot && path == "m_Area")
                            _facts.LootArea[referrerGuid] = guid;

                        if (live)
                        {
                            if (Classifier.PlacesUnit(owner, path))
                            {
                                _facts.PlacingRefs.TryGetValue(guid, out var n);
                                _facts.PlacingRefs[guid] = n + 1;
                            }
                            if (referrerIsUnit)
                            {
                                if (!_facts.UnitReferrers.TryGetValue(guid, out var units))
                                    _facts.UnitReferrers[guid] = units = new HashSet<string>();
                                units.Add(referrerGuid);
                            }
                            else
                            {
                                _facts.InboundLiveNonUnit.TryGetValue(guid, out var m);
                                _facts.InboundLiveNonUnit[guid] = m + 1;
                            }
                            // Пул подземелья живой, если на него ссылаются не только редакторские поля
                            if (_dungeonLoots.Contains(guid) && !Classifier.DungeonEditorFields.Contains(path))
                                _facts.LiveDungeonPools.Add(guid);
                        }

                        if (_items.TryGetValue(guid, out var rec))
                            rec.Refs.Add(new RawRef
                            {
                                ReferrerGuid = referrerGuid,
                                ReferrerName = referrer.name,
                                ReferrerType = referrerType,
                                ReferrerIsItem = referrerIsItem,
                                Live = live,
                                Owner = owner,
                                Path = path
                            });
                    });
                }
                catch (Exception ex)
                {
                    if (_walkErrors++ < 20) Main.Log.Warning($"Ошибка обхода {referrer.name}: {ex.Message}");
                }
            }

            PhaseProgress = (float)_cursor / Math.Max(1, _loaded.Count);
            Status = $"поиск ссылок: {_cursor}/{_loaded.Count}";

            if (_cursor < _loaded.Count) return;

            Main.Log.Log($"Обход завершён, ошибок обхода: {_walkErrors}, живых пулов DLC-подземелья: {_facts.LiveDungeonPools.Count}");
            _loaded = null; // больше не нужны — отпускаем до записи отчёта
            SetPhase(Phase.WaitBackground, "чтение сцен карт и английских названий...");
        }

        // ---------- Этап 4: фоновые задачи — английский пакет и сцены ----------

        private void WaitBackground()
        {
            if (Names.EnglishLoading || SceneScanner.Loading) return;
            if (Names.EnglishPack == null)
                Main.Log.Warning("Английский пакет локализации не загрузился (" + (Names.EnglishError ?? "нет файла") +
                                 "): типовые предметы определяются по названиям на языке игры, хуже");

            var scenes = SceneScanner.Result;
            _facts.UseScenes(scenes);
            if (scenes == null)
                Main.Log.Warning("Сцены карт не прочитаны (" + (SceneScanner.Error ?? "?") +
                                 "): сундуки и NPC считаются стоящими на картах");
            else
            {
                Main.Log.Log($"Сцен на диске: {scenes.OnDisk.Count}, прочитано: {scenes.Read}, ошибок: {scenes.Errors}, " +
                             $"GUID в сценах: {scenes.Guids.Count}, нет на диске сцен DLC: {_facts.MissingDlcScenes.Count}");
                if (scenes.FirstError != null) Main.Log.Warning("Первая ошибка чтения сцены: " + scenes.FirstError);
            }
            SetPhase(Phase.BuildReport, "запись отчёта...");
        }

        // ---------- Этап 5: отчёт ----------

        private void BuildReport()
        {
            foreach (var rec in _items.Values)
            {
                rec.DescribeNames();
                rec.Classify(_facts);
            }
            ItemRecord.ResolveLinks(_items);

            var skipped = new Dictionary<string, int>();
            var ordered = new List<ItemRecord>();
            foreach (var rec in _items.Values)
            {
                var reason = SkipReason(rec);
                if (reason == null) ordered.Add(rec);
                else
                {
                    skipped.TryGetValue(reason, out var n);
                    skipped[reason] = n + 1;
                }
            }
            ordered = ordered
                .OrderBy(r => (int)r.Verdict)
                .ThenBy(r => r.TypeName)
                .ThenByDescending(r => r.Cost)
                .ThenBy(r => r.DisplayNameOrDash, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            var path = Path.Combine(_modPath, $"ForgottenItems_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
            ReportWriter.WriteCsv(path, ordered);

            var counts = ordered
                .GroupBy(r => r.Verdict)
                .OrderBy(g => (int)g.Key)
                .Select(g => new KeyValuePair<Verdict, int>(g.Key, g.Count()))
                .ToList();

            // Проверка на здравый смысл: если почти ни на один предмет нет ни одной ссылки, скорее всего
            // обход не видит компоненты блюпринтов, и отчёт нельзя принимать всерьёз
            string warning = null;
            int noRefsAtAll = _items.Values.Count(r => r.Refs.Count == 0);
            if (_items.Count > 50 && noRefsAtAll > _items.Count * 0.9)
                warning = "почти ни на один предмет нет ссылок — вероятно, обход не заходит в компоненты блюпринтов; отчёт недостоверен";
            if (Names.EnglishPack == null)
                warning = (warning == null ? "" : warning + "; ") +
                          "английский пакет локализации не загрузился — типовые предметы отсеяны хуже";
            if (_facts.Scenes == null)
                warning = (warning == null ? "" : warning + "; ") +
                          "сцены карт не прочитаны — сундуки и NPC считаются стоящими на картах";
            else if (_facts.MissingDlcScenes.Count > 0)
                warning = (warning == null ? "" : warning + "; ") +
                          $"на диске нет {_facts.MissingDlcScenes.Count} сцен DLC — сундуки DLC и NPC не проверены " +
                          "(«сцены DLC не установлены»); установите DLC и повторите скан";

            LastResult = new ScanResult
            {
                ReportPath = path,
                Warning = warning,
                CountsByVerdict = counts,
                Preview = ordered.Where(r => Verdicts.IsCandidate(r.Verdict)).Take(300).ToList()
            };

            foreach (var kv in counts) Main.Log.Log($"{kv.Key}: {kv.Value}");
            Main.Log.Log("Не вошли в отчёт: " + string.Join(", ", skipped.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} — {kv.Value}")));
            if (warning != null) Main.Log.Warning(warning);
            Main.Log.Log("Отчёт: " + path);

            _phase = Phase.Done;
            Status = $"готово за {_total.Elapsed:mm\\:ss}, предметов в отчёте: {ordered.Count}";
            FreeWorkingData();
        }

        // Почему предмет не попадает в отчёт; null — попадает. Тот же отбор, что в скрипте.
        private string SkipReason(ItemRecord rec)
        {
            if (OnlyEquipment && !rec.IsEquipmentScope) return "не экипировка";
            if (rec.IsTest) return "тестовый";
            if (rec.IsNaturalWeapon) return "естественное оружие";
            if (rec.IsTrapWeapon) return "оружие ловушек";
            if (OnlyUnique && rec.GenericReason != null) return rec.GenericReason;
            return null;
        }

        private void SetPhase(Phase phase, string status)
        {
            _phase = phase;
            Status = status;
            PhaseProgress = 0;
        }

        // Отпускаем большие списки, чтобы сборщик мусора мог их убрать
        private void FreeWorkingData()
        {
            _guids = null;
            _loaded = null;
            _items = null;
            _dungeonLoots = null;
            _startPresets = null;
            _facts = null;
        }
    }
}
