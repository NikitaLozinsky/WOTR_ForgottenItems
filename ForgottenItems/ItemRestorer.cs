using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Kingmaker.Blueprints;
using Kingmaker.Blueprints.Items;
using Kingmaker.Blueprints.JsonSystem;
using Kingmaker.Blueprints.Loot;
using UnityEngine;

namespace ForgottenItems
{
    /// <summary>
    /// Описание предмета, возвращаемого в игру (к какому торговцу и в каком количестве).
    /// </summary>
    public class RestoredItem
    {
        public string ItemGuid { get; }
        public string VendorTableGuid { get; }
        public int Count { get; }
        public string Description { get; }

        public RestoredItem(string itemGuid, string vendorTableGuid, int count, string description)
        {
            ItemGuid = itemGuid;
            VendorTableGuid = vendorTableGuid;
            Count = count;
            Description = description;
        }
    }

    /// <summary>
    /// Модуль восстановления забытых предметов в таблицах торговцев игры.
    /// </summary>
    public static class ItemRestorer
    {
        // Быстрый доступ к приватным полям через Harmony
        private static readonly AccessTools.FieldRef<LootItem, LootItemType> LootItem_Type =
            AccessTools.FieldRefAccess<LootItem, LootItemType>("m_Type");

        private static readonly AccessTools.FieldRef<LootItem, BlueprintItemReference> LootItem_Item =
            AccessTools.FieldRefAccess<LootItem, BlueprintItemReference>("m_Item");

        private static readonly AccessTools.FieldRef<LootItemsPackFixed, LootItem> Pack_Item =
            AccessTools.FieldRefAccess<LootItemsPackFixed, LootItem>("m_Item");

        private static readonly AccessTools.FieldRef<LootItemsPackFixed, int> Pack_Count =
            AccessTools.FieldRefAccess<LootItemsPackFixed, int>("m_Count");

        public static bool Enabled = true;
        public static int RestoredCount { get; private set; }

        // Стартовый список предметов для первой проверки (1 глава: Сердце Защитника)
        public static readonly List<RestoredItem> Registry = new List<RestoredItem>
        {
            // Оружие у Джорана Вейна (Сердце Защитника, кузнец)
            // Weapon_DefendersHeartVendorTable: 5f17d3b47752fb94abe8c98534af8920
            new RestoredItem(
                "2f771b62ffb4bdf45a425ba0a0130217", // Longbow of Erastil
                "5f17d3b47752fb94abe8c98534af8920",
                1,
                "Длинный лук Эрастила (Longbow of Erastil) — лук из Kingmaker / SSS"
            ),
            new RestoredItem(
                "e6193f290bd809945bad1a9f2ca15a1a", // Trollreaper
                "5f17d3b47752fb94abe8c98534af8920",
                1,
                "Троллеруб (Trollreaper) — кислотная секира +1 из Kingmaker"
            ),

            // Экипировка и украшения у Гемила Хофера (Сердце Защитника, торговец броней и утварью)
            // Equipment_DefendersHeartVendorTable: a7948df9d37efc34e841284cf883370e
            new RestoredItem(
                "4421a45952e4f2a40a11c1f409fe2e13", // Blessed Signet
                "a7948df9d37efc34e841284cf883370e",
                1,
                "Благословенный перстень (Blessed Signet) — кольцо из Kingmaker / SSS"
            ),
            new RestoredItem(
                "fdc95ffb7adbb9c48adfafc9546fa633", // KnightsHelmetItem
                "a7948df9d37efc34e841284cf883370e",
                1,
                "Рыцарский шлем (Knight's Helmet) — шлем SpecialEditions"
            )
        };

        /// <summary>
        /// Внедряет зарегистрированные предметы в соответствующие таблицы торговцев.
        /// Вызывается после инициализации кэша блюпринтов (BlueprintsCache.Init Postfix).
        /// </summary>
        public static void Apply()
        {
            if (!Enabled)
            {
                Main.Log?.Log("Восстановление предметов отключено в настройках.");
                return;
            }

            int count = 0;
            foreach (var entry in Registry)
            {
                try
                {
                    if (InjectItem(entry))
                        count++;
                }
                catch (Exception ex)
                {
                    Main.Log?.Error($"Ошибка внедрения предмета {entry.Description} ({entry.ItemGuid}): {ex}");
                }
            }

            RestoredCount = count;
            Main.Log?.Log($"Успешно восстановлено забытых предметов: {count}/{Registry.Count}");
        }

        private static bool InjectItem(RestoredItem entry)
        {
            var tableGuid = BlueprintGuid.Parse(entry.VendorTableGuid);
            var vendorTable = ResourcesLibrary.TryGetBlueprint<BlueprintSharedVendorTable>(tableGuid);
            if (vendorTable == null)
            {
                Main.Log?.Error($"Таблица торговца не найдена: {entry.VendorTableGuid} для предмета {entry.Description}");
                return false;
            }

            var itemGuid = BlueprintGuid.Parse(entry.ItemGuid);
            var item = ResourcesLibrary.TryGetBlueprint<BlueprintItem>(itemGuid);
            if (item == null)
            {
                Main.Log?.Error($"Блюпринт предмета не найден: {entry.ItemGuid} ({entry.Description})");
                return false;
            }

            // Проверяем, не добавлен ли этот предмет в таблицу уже ранее
            var existingPacks = vendorTable.GetComponents<LootItemsPackFixed>();
            if (existingPacks.Any(p => p.Item?.Item == item))
            {
                // Уже в таблице — пропускаем повторное добавление (идемпотентность)
                return true;
            }

            // Создаем компонент пака лута (в WotR BlueprintComponent — обычный C# класс)
            var pack = new LootItemsPackFixed
            {
                name = $"$ForgottenItems${item.name}",
                OwnerBlueprint = vendorTable
            };

            var lootItem = new LootItem();
            LootItem_Type(lootItem) = LootItemType.Item;

            var itemRef = BlueprintReferenceBase.CreateTyped<BlueprintItemReference>(item);
            LootItem_Item(lootItem) = itemRef;

            Pack_Item(pack) = lootItem;
            Pack_Count(pack) = Math.Max(1, entry.Count);

            // Добавляем компонент к таблице торговца
            vendorTable.ComponentsArray = vendorTable.ComponentsArray.Append(pack).ToArray();
            Main.Log?.Log($"Добавлен предмет [{item.name}] ({entry.ItemGuid}) в таблицу [{vendorTable.name}]. Описание: {entry.Description}");
            return true;
        }
    }

    /// <summary>
    /// Harmony-патч точки инициализации блюпринтов игры.
    /// </summary>
    [HarmonyPatch(typeof(BlueprintsCache), nameof(BlueprintsCache.Init))]
    internal static class BlueprintsCache_Init_Patch
    {
        private static bool _initialized = false;

        [HarmonyPostfix]
        internal static void Postfix()
        {
            if (_initialized) return;
            _initialized = true;

            try
            {
                ItemRestorer.Apply();
            }
            catch (Exception ex)
            {
                Main.Log?.Error($"Исключение при вызове ItemRestorer.Apply: {ex}");
            }
        }
    }
}
