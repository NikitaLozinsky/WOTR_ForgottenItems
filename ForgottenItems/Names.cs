using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Kingmaker.Blueprints.Items;
using Kingmaker.Blueprints.Items.Armors;
using Kingmaker.Blueprints.Items.Shields;
using Kingmaker.Blueprints.Items.Weapons;
using Kingmaker.Localization;
using Newtonsoft.Json;

namespace ForgottenItems
{
    // Имена предметов: собственное ли имя, типовой ли предмет, тестовый ли блюпринт.
    // Правила — те же, что в tools/build_items_list.py (generic_reason, TEST_NAME); менять вместе.
    internal static class Names
    {
        // ---------- Английский пакет локализации ----------

        // Типовой предмет узнаётся по английскому имени («Cold Iron Longsword», «+2»): правило не
        // должно зависеть от языка игры. Грузим enGB.json сами, в фоновом потоке — это ~20 МБ,
        // синхронно подвесило бы кадр. LocalizationManager.LoadPack для этого не годится:
        // он пишет в игровой лог и таймеры, а с фонового потока их трогать не стоит.
        private static Task<Dictionary<string, string>> _english;

        public static void StartLoadingEnglish(string streamingAssetsPath)
        {
            if (_english != null && _english.Status == TaskStatus.RanToCompletion) return;
            var path = Path.Combine(Path.Combine(streamingAssetsPath, "Localization"), "enGB.json");
            _english = Task.Run(() => LoadStrings(path));
        }

        public static bool EnglishLoading => _english != null && !_english.IsCompleted;

        // null — пакет не загрузился (нет файла, другой формат); тогда правило работает по текущему языку
        public static Dictionary<string, string> EnglishPack =>
            _english != null && _english.Status == TaskStatus.RanToCompletion ? _english.Result : null;

        public static string EnglishError => _english?.Exception?.GetBaseException().Message;

        private static Dictionary<string, string> LoadStrings(string path)
        {
            var dict = new Dictionary<string, string>(300_000);
            using (var reader = new JsonTextReader(new StreamReader(path)))
            {
                while (reader.Read())
                {
                    if (reader.TokenType != JsonToken.PropertyName || reader.Depth != 1 || (string)reader.Value != "strings")
                        continue;
                    reader.Read(); // начало объекта strings
                    while (reader.Read() && reader.TokenType == JsonToken.PropertyName)
                    {
                        var key = (string)reader.Value;
                        reader.Read();
                        if (reader.TokenType == JsonToken.String) dict[key] = (string)reader.Value;
                        else reader.Skip();
                    }
                    break;
                }
            }
            return dict;
        }

        // ---------- Строки предмета ----------

        // ПРОВЕРИТЬ в декомпиляции BlueprintItem: собственное имя лежит в приватном m_DisplayNameText.
        // Публичное Name не годится: у оружия без своего имени игра собирает его из типа и зачарований.
        private static readonly FieldInfo DisplayNameField =
            typeof(BlueprintItem).GetField("m_DisplayNameText", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        public static LocalizedString OwnName(BlueprintItem item) => DisplayNameField?.GetValue(item) as LocalizedString;

        // Ключ строки с учётом общих строк (Shared) — так же разворачивает его сама игра в LocalizedString.LoadString
        public static string Key(LocalizedString s)
        {
            for (int guard = 0; s != null && s.Shared != null && guard < 50; guard++)
                s = s.Shared.String;
            return string.IsNullOrEmpty(s?.Key) ? null : s.Key;
        }

        public static string English(LocalizedString s)
        {
            var key = Key(s);
            var dict = EnglishPack;
            return key != null && dict != null && dict.TryGetValue(key, out var text) ? Clean(text) : "";
        }

        // Не через неявное приведение LocalizedString к string: на ключ, которого нет в пакете,
        // оно отдаёт «[unknown key: …]», и такой предмет выглядел бы именованным (Amiri Sword и др.)
        public static string Current(LocalizedString s)
        {
            var key = Key(s);
            var pack = LocalizationManager.CurrentPack;
            if (key == null || pack == null) return "";
            try { return Clean(pack.GetText(key, reportUnknown: false)); }
            catch { return ""; }
        }

        // Разметка игры вида {g|Encyclopedia:...}текст{/g} в названиях не нужна
        private static readonly Regex Markup = new Regex(@"\{[^}]*\}");
        private static readonly Regex Spaces = new Regex(@"\s+");

        public static string Clean(string s) => Spaces.Replace(Markup.Replace(s ?? "", ""), " ").Trim();

        // Названия типа оружия/брони на английском: «longsword», «full plate». У щита тип берётся
        // с его бронекомпонента.
        public static HashSet<string> EnglishTypeNames(BlueprintItem item)
        {
            var result = new HashSet<string>();
            LocalizedString typeName = null, defaultName = null;
            try
            {
                switch (item)
                {
                    case BlueprintItemShield shield:
                        typeName = shield.ArmorComponent?.Type?.TypeName;
                        defaultName = shield.ArmorComponent?.Type?.DefaultName;
                        break;
                    case BlueprintItemWeapon weapon:
                        typeName = weapon.Type?.TypeName;
                        defaultName = weapon.Type?.DefaultName;
                        break;
                    case BlueprintItemArmor armor:
                        typeName = armor.Type?.TypeName;
                        defaultName = armor.Type?.DefaultName;
                        break;
                }
            }
            catch
            {
                // Битая ссылка на тип — считаем, что названия типа нет
            }
            foreach (var s in new[] { typeName, defaultName })
            {
                var text = English(s).ToLowerInvariant();
                if (text.Length > 0) result.Add(text);
            }
            return result;
        }

        // ---------- Типовой предмет ----------

        private static readonly Regex PlusN = new Regex(@"\+\s?\d");

        // Слова, которые вместе с названием типа дают типовой предмет: «Cold Iron Longsword»,
        // «Adamantine Chainmail», «Rusty Breastplate». Уникальные «Longbow of Erastil» или
        // «Death Crusher's Full Plate» тоже содержат название типа, поэтому сравнение — на
        // точное совпадение после снятия этих слов, а не на вхождение.
        private static readonly string[] GenericWords =
        {
            "cold iron", "adamantine", "mithral", "alchemical silver", "silver", "darkwood",
            "dragonhide", "composite", "rusty", "rotten", "standard"
        };

        // Почему предмет типовой, или null, если у него своё имя. name — английское имя
        // (или имя на текущем языке, если английский пакет не загрузился).
        public static string GenericReason(string name, ICollection<string> typeNames)
        {
            var low = name.ToLowerInvariant();
            if (PlusN.IsMatch(low)) return "+N";
            if (low.Contains("masterwork") || low.Contains("искусно сделанн")) return "masterwork";

            var stripped = true;
            var core = low;
            while (stripped)
            {
                stripped = false;
                foreach (var w in GenericWords)
                {
                    if (core.StartsWith(w + " ", StringComparison.Ordinal))
                    {
                        core = core.Substring(w.Length + 1);
                        stripped = true;
                    }
                }
            }
            return typeNames.Contains(core) || typeNames.Contains(low) ? "материал + тип" : null;
        }

        // ---------- Тестовый контент ----------

        // Тестовые юниты и пресеты узнаются по имени: EmberTestLevel16, Test_TrollBite_Hudge,
        // даже WoljifTestLeve13 (опечатка Owlcat). С заглавной T — чтобы не цеплять Contest и
        // Testament; TestOf — сюжетное (21_TestOfStarstone). Папки QA/Test видит только скрипт
        // по дампу — в рантайме путь блюпринта неизвестен.
        private static readonly Regex TestName = new Regex(@"(^|_)Test(?!Of)|Test(Leve|\d|_|$)");

        public static bool IsTestName(string blueprintName) =>
            !string.IsNullOrEmpty(blueprintName) && TestName.IsMatch(blueprintName);
    }
}
