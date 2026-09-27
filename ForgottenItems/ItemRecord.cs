using System;
using System.Collections.Generic;
using System.Linq;
using Kingmaker.Blueprints;
using Kingmaker.Blueprints.Items;
using Kingmaker.Blueprints.Items.Armors;
using Kingmaker.Blueprints.Items.Equipment;
using Kingmaker.Blueprints.Items.Shields;
using Kingmaker.Blueprints.Items.Weapons;

namespace ForgottenItems
{
    // Итоговая оценка предмета. Порядок = порядок сортировки в отчёте (самые интересные сверху).
    // Первые семь — кандидаты, остальные три — предмет так или иначе добывается.
    internal enum Verdict
    {
        NO_REFS,          // ни одной ссылки, кроме служебных списков DLC-подземелья
        TEST_ONLY,        // только тестовый контент
        NO_SOURCE,        // ссылки есть, но ни одна не выдаёт предмет
        SOURCE_ORPHANED,  // источник есть, но на сам источник никто не ссылается
        ITEM_LINK_ONLY,   // упоминается только другими предметами, и те недоступны
        NPC_ONLY,         // только в экипировке NPC
        DUNGEON_ONLY,     // только в пуле лута DLC-подземелья
        MECHANIC,         // часть механики способности/баффа, не предмет для игрока
        VIA_ITEM,         // доступен через другой доступный предмет
        HAS_SOURCE        // есть обычный источник
    }

    internal static class Verdicts
    {
        public static bool IsCandidate(Verdict v) => v <= Verdict.DUNGEON_ONLY;

        public static string Describe(Verdict v)
        {
            switch (v)
            {
                case Verdict.NO_REFS: return "не упоминается нигде, кроме служебных списков DLC-подземелья — главный кандидат";
                case Verdict.TEST_ONLY: return "упоминается только тестовым контентом";
                case Verdict.NO_SOURCE: return "ссылки только из условий/проверок/удаления — способа получить не видно";
                case Verdict.SOURCE_ORPHANED: return "источник мёртвый: сундук не на карте, NPC не расставлен, на торговца или реплику ничто не ссылается";
                case Verdict.ITEM_LINK_ONLY: return "упоминается только другими предметами, и те сами недоступны";
                case Verdict.NPC_ONLY: return "только в экипировке расставленного NPC — выпадает с трупа, если его можно убить";
                case Verdict.DUNGEON_ONLY: return "только в DLC-подземелье «Сокровища Полуночных островов»";
                case Verdict.MECHANIC: return "часть механики способности или баффа";
                case Verdict.VIA_ITEM: return "доступен через другой предмет (двойное оружие, полиморф)";
                case Verdict.HAS_SOURCE: return "есть обычный источник получения";
                default: return "";
            }
        }
    }

    // Как расценивать одну найденную ссылку
    internal enum RefKind
    {
        Source,   // способ получить: лут, торговец, награда, стартовые вещи класса
        Dungeon,  // пул лута DLC-подземелья
        Npc,      // экипировка/инвентарь юнита — выпадает с трупа (кроме естественного оружия)
        Natural,  // естественное оружие юнита — не лутается
        Link,     // упоминание другим предметом: осколок, вторая половина двойного оружия, полиморф
        Mechanic, // оружие как часть механики способности, баффа, полиморфа, катсцены
        Check,    // условие, проверка, удаление, триггер, цена у торговца — предмет не выдаёт
        List,     // служебный список DLC-подземелья (исключения) — на вердикт не влияет
        Test      // ссылка из тестового блюпринта
    }

    // Классификация ссылки по паре «держатель + путь поля». Таблицы — те же, что в
    // tools/build_items_list.py (SOURCE_HOLDERS и т. д.); менять вместе.
    //
    // Почему не маркеры в имени типа, как раньше: маркер Vendor делал источником
    // ChangeVendorPrices и VendorDealTrigger, маркер Loot — списки исключений DLC-подземелья
    // (из-за них почти вся экипировка игры выглядела «с источником»), а стартовые вещи класса
    // (BlueprintCharacterClass.m_StartingItems) по имени типа не узнать вовсе.
    internal static class Classifier
    {
        private static readonly HashSet<string> SourceOwners = new HashSet<string>
        {
            "BlueprintLoot",                                     // сундуки на картах
            "LootItemsPackFixed", "LootItemsPackFixedAndNotInPlayerInitialInventory",
            "LootItemsPackVariable", "LootRandomItem",           // лут юнитов и таблицы торговцев
            "TrashLootSettings",                                 // случайный «мусорный» лут
            "AddItemToPlayer", "AddItemsToCollection",
            "AddStartingEquipment",
            "KingdomActionGiveLoot", "AddPremiumReward",
            "ContextActionAddRandomTrashItem",
        };

        // Держатели, у которых источником служат только некоторые поля
        private static readonly Dictionary<string, string[]> SourceFields = new Dictionary<string, string[]>
        {
            ["CraftRoot"] = new[] { "m_ScrollsItems[]", "m_PotionsItems[]" }, // остальное — ингредиенты
            ["BlueprintCharacterClass"] = new[] { "m_StartingItems[]" },
            ["BlueprintArchetype"] = new[] { "m_StartingItems[]" },
            ["BlueprintGlobalMapPoint"] = new[] { "Loot[].m_Item", "Ingredients[].Ingredient" },
            ["BlueprintRoot"] = new[] { "m_CoinItem", "SystemMechanics.m_GoldCoin" },
        };

        // DLC-подземелье. BlueprintDungeonLoot — не всегда пул лута: DungeonLootExclude (~2800
        // предметов) и DungeonLootVendorExclude — списки исключений, часть списков — заготовки для
        // сборки в редакторе. Пулом считается только список, на который ссылается что-то кроме
        // этих редакторских полей (BlueprintDungeonRoot.m_Loot, DungeonAddLootToVendor) — это
        // считает Scanner. В DungeonLootExclude сидят все уникальные предметы подряд, и забытые,
        // и кампанийные, так что упоминание там ни о чём не говорит.
        public const string DungeonLootType = "BlueprintDungeonLoot";
        private static readonly HashSet<string> DungeonOwners = new HashSet<string> { "BlueprintDungeonIslandRewardLoot", "BoonLogicItem" };
        private static readonly HashSet<string> DungeonPoolFields = new HashSet<string> { "m_Items[]", "OptionalItems[].m_Item" };
        public static readonly HashSet<string> DungeonEditorFields = new HashSet<string>
            { "Filter.m_LootExclude[]", "Filter.m_LootInclude[]", "m_LootIncompatible[]" };

        private static readonly HashSet<string> NaturalFields = new HashSet<string>
            { "Body.m_AdditionalLimbs[]", "Body.m_AdditionalSecondaryLimbs[]", "Body.m_EmptyHandWeapon" };

        private static readonly HashSet<(string, string)> LinkFields = new HashSet<(string, string)>
        {
            ("BlueprintItemWeapon", "m_SecondWeapon"), ("BlueprintItemShield", "m_ArmorComponent"),
            ("BlueprintItemShield", "m_WeaponComponent"), ("ItemPolymorph", "m_PolymorphItems[]"),
            ("ItemDlcRestriction", "m_ChangeTo"),
        };

        private static readonly HashSet<string> MechanicOwners = new HashSet<string>
        {
            "Polymorph", "AbilityDeliverProjectile", "AbilityDeliverTouch", "AbilityDeliverClashingRocks",
            "EmptyHandWeaponOverride", "AddAdditionalLimb", "AddAdditionalLimbIfHasFact", "AddKineticistBlade",
            "AddCalculatedWeapon", "SetChargeWeapon", "AddSecondaryAttacks", "FastBombs", "AddMaskOfRazmiry",
            "BlueprintCategoryDefaults", "CommandEquipWeaponTemporally", "CommandEquipItemsTemporally",
        };

        // Запасной вариант для держателей, которых нет в таблицах (всплывут в новой версии игры).
        // Всплыл пропущенный тип-источник — дописывать в SourceOwners/SourceFields здесь и в скрипте.
        private static readonly string[] FallbackMarkers = { "Loot", "AddItem", "GiveItem", "Reward" };

        // Ссылки на NPC, которые не ставят его туда, где его можно убить и обыскать или взять в отряд:
        // реплики (говорящий, слушатель), условия и проверки, баркбантеры, копии SummonUnitCopy (по коду
        // они Unlootable) и армии крестового похода (в тактических боях лута нет). Чёрный, а не белый
        // список — чтобы незнакомый вид ссылки в новой версии игры считался ставящим и не объявлял NPC
        // мёртвым зря. Тот же список — NON_PLACING_UNIT_HOLDERS в скрипте.
        private static readonly HashSet<string> NonPlacingUnitOwners = new HashSet<string>
        {
            "BlueprintCue", "BlueprintBarkBanter", "BlueprintCompanionStory", "BlueprintCookingRecipe",
            "CompanionInParty", "CompanionIsDead", "UnitWithBlueprintExists", "PartyUnitByNumber", "RandomPartyUnit",
            "ContextConditionTargetIsBlueprint", "LocationRestriction", "UnitHealthTrigger", "SpawnUnitTrigger",
            "UnitBlueprint", "PretendUnit", "Polymorph", "Unrecruit", "KeepCompanionHidden",
            "EtudeBracketSetCompanionPosition", "ReplaceFeature", "FillSharedVendorTable", "SummonUnitCopy",
            "BlueprintArmyPreset", "BlueprintArmyLeader", "KingdomRoot", "KingdomUnitsGrowthIncrease",
            "KingdomTacticalArmyFeature", "AddTacticalArmyFeature", "BuildingUnitGrowthIncrease",
            "UnlockUnitsGrowth", "ContextActionSummonTacticalSquad", "TacticalCombatRider",
        };

        private static readonly HashSet<(string, string)> NonPlacingUnitFields = new HashSet<(string, string)>
        {
            ("BlueprintDungeonArmy", "m_ExcludeUnits[]"), ("AddFacts", "Dummy")
        };

        public static bool PlacesUnit(string owner, string path) =>
            !NonPlacingUnitOwners.Contains(owner) && !NonPlacingUnitFields.Contains((owner, path));

        // Автотесты QA (Clockwork, Arbiter): в обычной игре не выполняются, их ссылки — тестовые
        public static readonly HashSet<string> TestTypes = new HashSet<string>
        {
            "BlueprintClockworkScenario", "BlueprintClockworkScenarioPart", "BlueprintArbiterInstruction", "BlueprintArbiterRoot"
        };

        // Типы источников, для которых «ноль входящих ссылок» действительно значит «недостижим».
        // Сундуки (BlueprintLoot), юниты, ActionsHolder и этюды подключаются из сцен или сами
        // ссылаются на родителя, так что ноль входящих у них — норма.
        public static readonly HashSet<string> OrphanCapable = new HashSet<string>
        {
            "BlueprintCue", "BlueprintAnswer", "BlueprintCheck", "BlueprintUnitLoot",
            "BlueprintSharedVendorTable", "BlueprintKingdomProject", "BlueprintCrusadeEvent"
        };

        public static RefKind Classify(string owner, string path, string referrerType, bool referrerIsItem, bool liveDungeonPool)
        {
            if (SourceOwners.Contains(owner)) return RefKind.Source;
            if (owner == DungeonLootType)
                return liveDungeonPool && DungeonPoolFields.Contains(path) ? RefKind.Dungeon : RefKind.List;
            if (owner == "BlueprintDungeonRoot") return RefKind.List; // m_CarryOverItemsBlacklist
            if (DungeonOwners.Contains(owner)) return RefKind.Dungeon;
            if (SourceFields.TryGetValue(owner, out var fields))
                return Array.IndexOf(fields, path) >= 0 ? RefKind.Source : RefKind.Check;
            if (path.EndsWith("m_ShardItem", StringComparison.Ordinal) || LinkFields.Contains((owner, path)))
                return RefKind.Link;
            if (MechanicOwners.Contains(owner)) return RefKind.Mechanic;
            if (referrerType == "BlueprintUnit" && owner == "BlueprintUnit")
            {
                if (NaturalFields.Contains(path)) return RefKind.Natural;
                if (path.StartsWith("Body.", StringComparison.Ordinal) || path == "m_StartingInventory[]") return RefKind.Npc;
            }
            if (owner == "BlueprintSharedVendorTable" || owner == "BlueprintUnitLoot") return RefKind.Source;
            if (FallbackMarkers.Any(m => owner.IndexOf(m, StringComparison.Ordinal) >= 0)) return RefKind.Source;
            if (referrerIsItem && owner == referrerType) return RefKind.Link;
            return RefKind.Check;
        }
    }

    // Ссылка на предмет как есть, до классификации: классифицировать можно только после обхода
    // всех блюпринтов — живость пула DLC-подземелья выясняется по ссылкам на сам пул.
    internal struct RawRef
    {
        public string ReferrerGuid;
        public string ReferrerName;
        public string ReferrerType;
        public bool ReferrerIsItem;
        public bool Live;   // ссылающийся блюпринт не тестовый
        public string Owner;
        public string Path;
        public Placement Placement; // для источников и NPC — заполняется в Classify

        public string Describe()
        {
            var where = Owner == ReferrerType ? $"{ReferrerName} ({Owner}.{Path})" : $"{ReferrerName} ({ReferrerType} → {Owner}.{Path})";
            switch (Placement)
            {
                case Placement.NotPlaced: return where + " — нигде не стоит";
                case Placement.Unknown: return where + " — сцены DLC не установлены";
                default: return where;
            }
        }
    }

    // Стоит ли источник хоть на одной карте
    internal enum Placement { Placed, Unknown, NotPlaced }

    // Данные, собранные сканером за весь обход, — нужны для вердиктов.
    //
    // Расстановка — та же, что Placement в tools/build_items_list.py; менять вместе.
    // Сундук (BlueprintLoot) и источник из OrphanCapable живы, если упомянуты в сцене или на них
    // ссылается живой блюпринт; ссылка от NPC засчитывается, только если сам NPC расставлен.
    // NPC расставлен, если упомянут в сцене или на него есть живая ставящая ссылка (призыв, спаун,
    // случайная встреча, вербовка — всё, кроме Classifier.PlacesUnit == false).
    // Сцены DLC ставятся вместе с DLC и могут отсутствовать на диске. Имя сцены DLC начинается с
    // номера DLC («DLC3_...»); DLC установлено, если на диске есть хоть одна его сцена. Сцены
    // неустановленного DLC — «неизвестно», и вердикт не меняется: сундук — если это сцена его
    // локации (m_Area), NPC — если не установлено хоть одно DLC (базового юнита могли расставить и
    // в DLC-сцене). Отсутствующая сцена установленного DLC или кампании — вырезанная локация
    // (DLC3/!Obsolete, этажи ритуального дома DLC6), её содержимое мертво. Без сцен вовсе всё
    // считается расставленным.
    internal sealed class ScanFacts
    {
        public readonly Dictionary<string, int> PlacingRefs = new Dictionary<string, int>();         // живые ссылки, ставящие NPC в мир или в отряд
        public readonly Dictionary<string, int> InboundLiveNonUnit = new Dictionary<string, int>();  // живые входящие ссылки не от NPC
        public readonly Dictionary<string, HashSet<string>> UnitReferrers = new Dictionary<string, HashSet<string>>(); // живые NPC, ссылающиеся на цель
        public readonly HashSet<string> LiveDungeonPools = new HashSet<string>();
        public readonly Dictionary<string, string> AreaScene = new Dictionary<string, string>();     // локация → её mechanics-сцена
        public readonly Dictionary<string, string> LootArea = new Dictionary<string, string>();      // сундук → локация (m_Area)

        public SceneScan Scenes;                                   // null — сцены не прочитаны
        public List<string> MissingDlcScenes = new List<string>(); // сцены неустановленных DLC

        private readonly Dictionary<string, Placement> _units = new Dictionary<string, Placement>();
        private readonly HashSet<string> _installedDlcs = new HashSet<string>();

        public void UseScenes(SceneScan scenes)
        {
            Scenes = scenes;
            if (scenes == null) return;
            foreach (var name in scenes.OnDisk)
                if (name.StartsWith("dlc", StringComparison.Ordinal))
                    _installedDlcs.Add(DlcOf(name));
            MissingDlcScenes = AreaScene.Values
                .Where(DlcNotInstalled)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        // Сцены нет на диске, потому что её DLC не установлено (а не потому, что локацию вырезали)
        private bool DlcNotInstalled(string scene)
        {
            var s = scene.ToLowerInvariant();
            return Scenes != null && s.StartsWith("dlc", StringComparison.Ordinal) && !Scenes.OnDisk.Contains(s)
                   && !_installedDlcs.Contains(DlcOf(s));
        }

        private static string DlcOf(string lowerSceneName)
        {
            var underscore = lowerSceneName.IndexOf('_');
            return underscore < 0 ? lowerSceneName : lowerSceneName.Substring(0, underscore);
        }

        public Placement Unit(string unit)
        {
            if (_units.TryGetValue(unit, out var cached)) return cached;
            Placement result;
            if (Scenes == null || Scenes.Guids.Contains(unit) || Count(PlacingRefs, unit) > 0) result = Placement.Placed;
            else result = MissingDlcScenes.Count > 0 ? Placement.Unknown : Placement.NotPlaced;
            _units[unit] = result;
            return result;
        }

        public Placement Source(string guid, string type)
        {
            if (type == "BlueprintUnit") return Unit(guid);
            if (type != "BlueprintLoot" && !Classifier.OrphanCapable.Contains(type)) return Placement.Placed;
            if (Scenes != null && Scenes.Guids.Contains(guid)) return Placement.Placed;
            if (Count(InboundLiveNonUnit, guid) > 0) return Placement.Placed;
            if (UnitReferrers.TryGetValue(guid, out var units))
            {
                var placements = units.Select(Unit).ToList();
                if (placements.Contains(Placement.Placed)) return Placement.Placed;
                if (placements.Contains(Placement.Unknown)) return Placement.Unknown;
            }
            if (type == "BlueprintLoot")
            {
                if (Scenes == null) return Placement.Placed; // без сцен сундук считаем стоящим, как раньше
                if (LootArea.TryGetValue(guid, out var area) && AreaScene.TryGetValue(area, out var scene)
                    && DlcNotInstalled(scene))
                    return Placement.Unknown;
            }
            return Placement.NotPlaced;
        }

        private static int Count(Dictionary<string, int> d, string key) => d.TryGetValue(key, out var n) ? n : 0;
    }

    internal sealed class ItemRecord
    {
        public readonly BlueprintItem Item;
        public readonly string Guid;
        public readonly string BlueprintName;
        public readonly string TypeName;
        public readonly int Cost;
        public readonly bool IsTest;

        public readonly List<RawRef> Refs = new List<RawRef>();
        public readonly Dictionary<RefKind, List<RawRef>> Kinds = new Dictionary<RefKind, List<RawRef>>();

        // Заполняются в DescribeNames — после загрузки английского пакета
        public string DisplayName = "";   // собственное имя на языке игры
        public string EnglishName = "";   // собственное имя на английском
        public string GenericReason;      // почему предмет типовой; null — уникальный

        public Verdict Verdict { get; private set; }

        public string DisplayNameOrDash => DisplayName.Length > 0 ? DisplayName : EnglishName.Length > 0 ? EnglishName : "—";
        public bool HasOwnName => DisplayName.Length > 0 || EnglishName.Length > 0;
        public int Count(RefKind kind) => Kinds.TryGetValue(kind, out var list) ? list.Count : 0;

        public ItemRecord(BlueprintItem item)
        {
            Item = item;
            Guid = Guids.Normalize(item.AssetGuid.ToString());
            BlueprintName = item.name;
            TypeName = item.GetType().Name;
            Cost = Safe(() => item.Cost, 0);
            IsTest = Names.IsTestName(item.name);
        }

        // Экипировка плюс «прочие» расходники (колчаны и т. п.) — без зелий, свитков и жезлов
        public bool IsEquipmentScope =>
            Item is BlueprintItemWeapon || Item is BlueprintItemArmor || Item is BlueprintItemShield
            || (Item is BlueprintItemEquipment && !(Item is BlueprintItemEquipmentUsable))
            || (Item is BlueprintItemEquipmentUsable usable && usable.Type == UsableItemType.Other);

        public bool IsNaturalWeapon => Item is BlueprintItemWeapon w && Safe(() => w.IsNatural, false);

        // Оружие ловушек (TrapDagger_LvlNN, «Шипы»): обычный тип Dagger, ни одной ссылки — по
        // имени блюпринта. Оружием проверяем, чтобы не задеть перчатки с похожим именем.
        public bool IsTrapWeapon => Item is BlueprintItemWeapon && BlueprintName.StartsWith("Trap", StringComparison.Ordinal);

        public void DescribeNames()
        {
            var own = Names.OwnName(Item);
            DisplayName = Names.Current(own);
            EnglishName = Names.English(own);
            if (!HasOwnName)
            {
                GenericReason = "без собственного имени";
                return;
            }
            var reason = Names.GenericReason(EnglishName.Length > 0 ? EnglishName : DisplayName, Names.EnglishTypeNames(Item));
            GenericReason = reason == null ? null : "типовой: " + reason;
        }

        public void Classify(ScanFacts facts)
        {
            Kinds.Clear();
            foreach (var raw in Refs)
            {
                var r = raw;
                var kind = r.Live
                    ? Classifier.Classify(r.Owner, r.Path, r.ReferrerType, r.ReferrerIsItem, facts.LiveDungeonPools.Contains(r.ReferrerGuid))
                    : RefKind.Test;
                if (kind == RefKind.Source) r.Placement = facts.Source(r.ReferrerGuid, r.ReferrerType);
                else if (kind == RefKind.Npc) r.Placement = facts.Unit(r.ReferrerGuid);
                if (!Kinds.TryGetValue(kind, out var list)) Kinds[kind] = list = new List<RawRef>();
                list.Add(r);
            }

            // Порядок важен: живой источник перевешивает всё, пул подземелья и расставленный NPC —
            // мёртвые источники (предмет всё-таки добывается, пусть в DLC или с трупа).
            // «Неизвестно» (сцены DLC не установлены) считается живым: доказать смерть нечем.
            if (Alive(RefKind.Source)) Verdict = Verdict.HAS_SOURCE;
            else if (Count(RefKind.Dungeon) > 0) Verdict = Verdict.DUNGEON_ONLY;
            else if (Alive(RefKind.Npc)) Verdict = Verdict.NPC_ONLY;
            else if (Count(RefKind.Source) > 0 || Count(RefKind.Npc) > 0) Verdict = Verdict.SOURCE_ORPHANED;
            else if (Count(RefKind.Link) > 0) Verdict = Verdict.ITEM_LINK_ONLY; // уточняется в ResolveLinks
            else if (Count(RefKind.Mechanic) > 0 || Count(RefKind.Natural) > 0) Verdict = Verdict.MECHANIC;
            else if (Count(RefKind.Check) > 0) Verdict = Verdict.NO_SOURCE;
            else if (Count(RefKind.Test) > 0) Verdict = Verdict.TEST_ONLY;
            else Verdict = Verdict.NO_REFS;
        }

        private bool Alive(RefKind kind) =>
            Kinds.TryGetValue(kind, out var list) && list.Any(r => r.Placement != Placement.NotPlaced);

        // Предмет, на который ссылается доступный предмет (вторая половина двойного оружия, форма
        // полиморфа), доступен вместе с ним. Цепочки короткие, но проходим до неподвижной точки.
        public static void ResolveLinks(Dictionary<string, ItemRecord> items)
        {
            bool changed = true;
            while (changed)
            {
                changed = false;
                foreach (var rec in items.Values)
                {
                    if (rec.Verdict != Verdict.ITEM_LINK_ONLY) continue;
                    if (rec.Kinds[RefKind.Link].Any(r => items.TryGetValue(r.ReferrerGuid, out var linker) && IsObtainable(linker.Verdict)))
                    {
                        rec.Verdict = Verdict.VIA_ITEM;
                        changed = true;
                    }
                }
            }
        }

        private static bool IsObtainable(Verdict v) =>
            v == Verdict.HAS_SOURCE || v == Verdict.DUNGEON_ONLY || v == Verdict.NPC_ONLY || v == Verdict.VIA_ITEM;

        // «источник: Referrer (Owner.path); ...» по видам — для отчёта
        public string RefsText(int perKind)
        {
            var parts = new List<string>();
            foreach (var kv in Kinds.OrderBy(kv => (int)kv.Key))
            {
                var shown = kv.Value.Take(perKind).Select(r => r.Describe());
                var more = kv.Value.Count > perKind ? $"; и ещё {kv.Value.Count - perKind}" : "";
                parts.Add($"{KindName(kv.Key)}: {string.Join("; ", shown)}{more}");
            }
            return string.Join(" | ", parts);
        }

        public static string KindName(RefKind kind)
        {
            switch (kind)
            {
                case RefKind.Source: return "источник";
                case RefKind.Dungeon: return "DLC-подземелье";
                case RefKind.Npc: return "NPC";
                case RefKind.Natural: return "естеств.";
                case RefKind.Link: return "предмет";
                case RefKind.Mechanic: return "механика";
                case RefKind.Check: return "проверка";
                case RefKind.List: return "служебный список";
                case RefKind.Test: return "тест";
                default: return kind.ToString();
            }
        }

        private static T Safe<T>(Func<T> f, T fallback)
        {
            try { return f(); } catch { return fallback; }
        }
    }

    internal static class Guids
    {
        // Приводим GUID к одному виду: 32 hex-символа в нижнем регистре, без дефисов.
        // Пустой/нулевой GUID → null.
        public static string Normalize(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var s = raw.Replace("-", "").Trim().ToLowerInvariant();
            if (s.Length == 0 || s.All(c => c == '0')) return null;
            return s;
        }
    }
}
