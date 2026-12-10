using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityModManagerNet;

namespace ForgottenItems
{
    // Точка входа мода (указана в Info.json → EntryMethod)
    public static class Main
    {
        internal static UnityModManager.ModEntry ModEntry;
        internal static UnityModManager.ModEntry.ModLogger Log;

        private static Scanner _scanner;
        private static Vector2 _scroll;

        public static bool Load(UnityModManager.ModEntry modEntry)
        {
            ModEntry = modEntry;
            Log = modEntry.Logger;
            _scanner = new Scanner(modEntry.Path);

            try
            {
                var harmony = new Harmony(modEntry.Info.Id);
                harmony.PatchAll(Assembly.GetExecutingAssembly());
            }
            catch (System.Exception ex)
            {
                Log.Error($"Ошибка при инициализации Harmony: {ex}");
            }

            modEntry.OnGUI = OnGUI;
            // OnUpdate вызывается каждый кадр. Сканер делает работу маленькими порциями,
            // чтобы игра не зависала на минуту целиком, а просто немного подтормаживала.
            modEntry.OnUpdate = (entry, deltaTime) => _scanner.Tick();
            return true;
        }

        private static void OnGUI(UnityModManager.ModEntry entry)
        {
            var s = _scanner;

            GUILayout.Label("=== Восстановление забытых предметов ===");
            GUILayout.Label($"Статус: {(ItemRestorer.Enabled ? "Включено" : "Отключено")}. Внедрено в таблицы торговцев: {ItemRestorer.RestoredCount}/{ItemRestorer.Registry.Count}");
            GUILayout.Space(5);
            GUILayout.Label("Список активных предметов для восстановления:");
            foreach (var item in ItemRestorer.Registry)
            {
                GUILayout.Label($" • {item.Description}");
            }
            GUILayout.Space(10);

            GUILayout.Label("=== Сканер блюпринтов ===");
            GUILayout.Label("Ищет предметы, у которых в блюпринтах не видно способа получения (лут, торговцы, награды).");
            GUILayout.Label("Внимание: лут, расставленный прямо на картах (сундуки в сценах), в блюпринтах не виден — см. README.");
            GUILayout.Space(5);

            GUI.enabled = !s.IsRunning;
            s.OnlyEquipment = GUILayout.Toggle(s.OnlyEquipment, " Только экипировка и «прочие» расходники вроде колчанов (без зелий, свитков, жезлов)");
            s.OnlyUnique = GUILayout.Toggle(s.OnlyUnique, " Только уникальные: своё имя, без «+N», Masterwork и «материал + тип» (Cold Iron Longsword)");
            if (GUILayout.Button(s.IsRunning ? "Идёт сканирование..." : "Сканировать", GUILayout.Width(250)))
                s.Start();
            GUI.enabled = true;

            if (s.IsRunning && GUILayout.Button("Отменить", GUILayout.Width(250)))
                s.Cancel();

            GUILayout.Label("Статус: " + s.Status);
            if (s.IsRunning)
                GUILayout.Label($"Прогресс этапа: {s.PhaseProgress:P0}");

            var result = s.LastResult;
            if (result == null) return;

            GUILayout.Space(10);
            GUILayout.Label("Отчёт сохранён: " + result.ReportPath);
            if (!string.IsNullOrEmpty(result.Warning))
                GUILayout.Label("⚠ " + result.Warning);

            foreach (var kv in result.CountsByVerdict)
                GUILayout.Label($"  {kv.Key}: {kv.Value} — {Verdicts.Describe(kv.Key)}");

            GUILayout.Space(5);
            GUILayout.Label($"Кандидаты (первые {result.Preview.Count}, от NO_REFS до DUNGEON_ONLY):");
            _scroll = GUILayout.BeginScrollView(_scroll, GUILayout.Height(300));
            foreach (var rec in result.Preview)
            {
                var english = rec.EnglishName.Length > 0 && rec.EnglishName != rec.DisplayName ? $" / {rec.EnglishName}" : "";
                GUILayout.Label($"[{rec.Verdict}] {rec.DisplayNameOrDash}{english} — {rec.BlueprintName} ({rec.TypeName}, {rec.Cost} зм)");
            }
            GUILayout.EndScrollView();
        }
    }
}
