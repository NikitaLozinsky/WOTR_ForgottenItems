"""
Строит ITEMS.md — рабочий список предметов, у которых в блюпринтах не видно способа
получения. Это офлайн-двойник скана из игры: читает не загруженные блюпринты, а
JSON-дамп ($WOTR_BLUEPRINTS), поэтому работает без запуска игры и знает то, чего
рантайм не видит, — папку блюпринта в дампе (тестовый контент отсеивается по ней).

Запуск из корня проекта:
    python tools/build_items_list.py [--cache ФАЙЛ]

Полный проход по дампу — 5–10 минут: упирается в открытие 236 тысяч файлов, а не в
процессор. --cache сохраняет граф ссылок в pickle и при следующем запуске берёт его
оттуда; класть кэш в scratchpad или %TEMP%, не в проект. После обновления игры или
дампа кэш удалить.

Колонки «Статус» и «Заметка» в ITEMS.md заполняются вручную и при перегенерации
переносятся по GUID — перезапуск ничего не затирает.

Сцены карт ($WOTR_PATH/Bundles/*.scenes) читаются, чтобы проверить, стоят ли сундуки и
NPC-источники хоть на одной карте. Для распаковки нужен модуль lz4
(python -m pip install lz4); без него скрипт работает как раньше и пишет об этом в ITEMS.md.
"""
import argparse
import collections
import datetime
import hashlib
import json
import os
import pickle
import re
import sys
import time
from multiprocessing import Pool

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT_MD = os.path.join(ROOT, "ITEMS.md")
KNOWN_TXT = os.path.join(ROOT, "tools", "known_items.txt")

ITEM_TYPES_EXTRA = ("BlueprintHiddenItem", "BlueprintIngredient")
NOT_ITEMS = ("BlueprintItemsList",)  # имя начинается с BlueprintItem, но это просто список ссылок
# BlueprintAreaPart и все наследники — у каждого своя сцена (m_DynamicScene)
AREA_TYPES = ("BlueprintAreaPart", "BlueprintArea", "BlueprintDungeonArea",
              "BlueprintTacticalCombatArea", "SettlementBlueprintArea")


def env(name):
    v = os.environ.get(name)
    if not v:
        sys.exit(f"Переменная окружения {name} пуста — см. CLAUDE.md, раздел 1.2")
    return v


def type_name(t):
    return t.split(", ", 1)[1] if ", " in t else t


def is_item_type(t):
    if t in NOT_ITEMS:
        return False
    return (t.startswith("BlueprintItem") and "Enchantment" not in t) or t in ITEM_TYPES_EXTRA


# ---------------------------------------------------------------- проход по дампу

def loc_key(ls):
    if not isinstance(ls, dict):
        return None
    if ls.get("m_Key"):
        return ls["m_Key"]
    sh = ls.get("Shared")
    return sh.get("stringkey") if isinstance(sh, dict) else None


def ref_guid(v):
    return v[4:].lower() if isinstance(v, str) and v.startswith("!bp_") else None


def parse(path):
    """Один .jbp → метаданные и все ссылки "!bp_<guid>" с держателем и путём поля.

    Держатель — ближайший объект с "$type" (компонент, экшен, условие или сам
    блюпринт); путь поля — от держателя вниз, индексы массивов свёрнуты в [].
    """
    try:
        with open(path, encoding="utf-8-sig") as f:
            o = json.load(f)
    except Exception as e:
        return ("ERR", path, repr(e))
    data = o.get("Data") or {}
    tname = type_name(data.get("$type", ""))
    guid = (o.get("AssetId") or "").lower()
    deleted = bool((o.get("Meta") or {}).get("ShadowDeleted"))

    refs = []
    stack = [(data, tname, "")]
    while stack:
        v, holder, p = stack.pop()
        if isinstance(v, dict):
            if v.get("$type"):
                holder, p = type_name(v["$type"]), ""
            for k, c in v.items():
                if k == "$type":
                    continue
                kp = (p + "." + k) if p else k
                if isinstance(c, str):
                    if c.startswith("!bp_"):
                        refs.append((c[4:].lower(), holder, kp))
                elif isinstance(c, (dict, list)):
                    stack.append((c, holder, kp))
        elif isinstance(v, list):
            for c in v:
                if isinstance(c, str):
                    if c.startswith("!bp_"):
                        refs.append((c[4:].lower(), holder, p + "[]"))
                elif isinstance(c, (dict, list)):
                    stack.append((c, holder, p + "[]"))

    extra = None
    if is_item_type(tname):
        extra = {
            "cost": data.get("m_Cost"),
            "notable": data.get("m_IsNotable"),
            "name_key": loc_key(data.get("m_DisplayNameText")),
            "comment": (data.get("Comment") or "").strip(),
            "type": ref_guid(data.get("m_Type")),                        # тип оружия / брони
            "armor_component": ref_guid(data.get("m_ArmorComponent")),   # у щита тип берётся отсюда
            "usable_type": data.get("Type") if tname == "BlueprintItemEquipmentUsable" else None,
        }
    elif tname in ("BlueprintWeaponType", "BlueprintArmorType", "BlueprintShieldType"):
        extra = {
            "natural": bool(data.get("m_IsNatural")),
            "name_keys": [k for k in (loc_key(data.get("m_TypeNameText")), loc_key(data.get("m_DefaultNameText"))) if k],
        }
    elif tname in AREA_TYPES:
        extra = {"scene": (data.get("m_DynamicScene") or {}).get("m_SceneName") or ""}

    rel = os.path.relpath(path, os.environ["WOTR_BLUEPRINTS"]).replace("\\", "/")
    return (guid, tname, rel, deleted, extra, refs)


def scan_dump():
    bp_root = env("WOTR_BLUEPRINTS")
    paths = [os.path.join(d, fn) for d, _, fs in os.walk(bp_root) for fn in fs if fn.endswith(".jbp")]
    print(f"Файлов в дампе: {len(paths)}", flush=True)
    bps, edges, errors = {}, [], []
    intern = {}
    I = lambda s: intern.setdefault(s, s)
    t0 = time.time()
    with Pool(os.cpu_count() or 4) as pool:
        for i, r in enumerate(pool.imap_unordered(parse, paths, chunksize=256), 1):
            if r[0] == "ERR":
                errors.append(r[1:])
                continue
            guid, tname, rel, deleted, extra, refs = r
            bps[guid] = (I(tname), rel, deleted, extra)
            g = I(guid)
            for dst, holder, field in refs:
                if dst != guid:  # ссылка на самого себя не в счёт
                    edges.append((g, I(dst), I(holder), I(field)))
            if i % 20000 == 0:
                print(f"  {i}/{len(paths)} за {time.time() - t0:.0f} с", flush=True)
    print(f"Блюпринтов: {len(bps)}, ссылок: {len(edges)}, ошибок чтения: {len(errors)}", flush=True)
    for e in errors[:10]:
        print("  ошибка:", e)
    return {"bps": bps, "edges": edges}


# ---------------------------------------------------------------- сцены карт

# Бандлы сцен — UnityFS со сжатием LZ4. Сцена ссылается на блюпринт строкой GUID, так что
# после распаковки блоков её видно простым поиском; разбирать сериализацию Unity не нужно.
# _static и _light — графика: проверено, GUID блюпринтов в них нет, а весят они 9 ГБ.
SCENE_SKIP_SUFFIXES = ("_static", "_light")
# Ровно 32 hex-символа: длиннее — это уже не GUID, а, например, хэш
SCENE_GUID_RE = re.compile(rb"(?<![0-9a-f])[0-9a-f]{32}(?![0-9a-f])")


def _unityfs_payload(path):
    import lz4.block

    def unpack(raw, comp, size):
        if comp == 0:
            return raw
        if comp in (2, 3):  # LZ4 и LZ4HC распаковываются одинаково
            return lz4.block.decompress(raw, uncompressed_size=size)
        raise ValueError(f"сжатие {comp} не поддерживается")

    with open(path, "rb") as f:
        b = f.read()
    if not b.startswith(b"UnityFS\0"):
        raise ValueError("не UnityFS")
    i = 8
    version = int.from_bytes(b[i:i + 4], "big"); i += 4
    i = b.index(b"\0", i) + 1  # версия формата
    i = b.index(b"\0", i) + 1  # версия Unity
    i += 8                     # размер файла
    csize, usize, flags = (int.from_bytes(b[i + k:i + k + 4], "big") for k in (0, 4, 8)); i += 12
    if version >= 7:
        i = (i + 15) // 16 * 16
    if flags & 0x80:  # таблица блоков в конце файла
        info = unpack(b[len(b) - csize:], flags & 0x3F, usize)
    else:
        info = unpack(b[i:i + csize], flags & 0x3F, usize); i += csize
    if flags & 0x200:
        i = (i + 15) // 16 * 16
    count = int.from_bytes(info[16:20], "big")
    out, j = [], 20
    for _ in range(count):
        u, c = int.from_bytes(info[j:j + 4], "big"), int.from_bytes(info[j + 4:j + 8], "big")
        fl = int.from_bytes(info[j + 8:j + 10], "big"); j += 10
        out.append(unpack(b[i:i + c], fl & 0x3F, u)); i += c
    return b"".join(out)


def _scan_scene(path):
    try:
        return {m.decode() for m in SCENE_GUID_RE.findall(_unityfs_payload(path))}, None
    except Exception as e:
        return None, f"{os.path.basename(path)}: {e!r}"


def scenes_fingerprint():
    # Не hash(): для строк он случайный от запуска к запуску
    bundles = os.path.join(env("WOTR_PATH"), "Bundles")
    listing = sorted((e.name, e.stat().st_size, int(e.stat().st_mtime))
                     for e in os.scandir(bundles) if e.name.endswith(".scenes"))
    return hashlib.sha1(repr(listing).encode()).hexdigest()


def scan_scenes(known_guids):
    """{"guids": GUID блюпринтов, упомянутых в сценах, "on_disk": имена сцен на диске} или None без lz4."""
    try:
        import lz4.block  # noqa: F401 — только проверка, что модуль есть
    except ImportError:
        print("Модуля lz4 нет — сцены не читаются (python -m pip install lz4)", flush=True)
        return None
    bundles = os.path.join(env("WOTR_PATH"), "Bundles")
    names = [n for n in os.listdir(bundles) if n.endswith(".scenes")]
    todo = [os.path.join(bundles, n) for n in names if not n[:-7].endswith(SCENE_SKIP_SUFFIXES)]
    print(f"Сцен на диске: {len(names)}, читается: {len(todo)}", flush=True)
    guids, errors = set(), []
    with Pool(min(6, os.cpu_count() or 4)) as pool:
        for found, err in pool.imap_unordered(_scan_scene, todo, chunksize=4):
            if err:
                errors.append(err)
            else:
                guids |= found & known_guids
    print(f"Блюпринтов в сценах: {len(guids)}, ошибок чтения сцен: {len(errors)}", flush=True)
    for e in errors[:10]:
        print("  ошибка:", e)
    return {"guids": guids, "on_disk": {n[:-7].lower() for n in names}, "errors": len(errors)}


# ---------------------------------------------------------------- классификация ссылок

# Вид ссылки на предмет:
SOURCE = "source"      # способ получить: лут, торговец, награда, стартовые вещи класса
DUNGEON = "dungeon"    # пул лута DLC-подземелья «Сокровища Полуночных островов» (папка Dugeons)
NPC = "npc"            # экипировка/инвентарь юнита — выпадает с трупа (кроме естественного оружия)
NATURAL = "natural"    # естественное оружие юнита (когти, укусы) — не лутается
LINK = "link"          # упоминание другим предметом: осколок, вторая половина двойного оружия, полиморф
MECHANIC = "mechanic"  # оружие/предмет как часть механики способности, баффа, полиморфа, катсцены
CHECK = "check"        # условие, проверка, удаление, триггер, цена у торговца — предмет не выдаёт
LIST = "list"          # служебный список DLC-подземелья (исключения и т. п.) — на вердикт не влияет

# Держатели, чья ссылка — способ получить предмет (с любым полем).
# Эвристика мода по маркерам в имени типа тут не годится: она считает источником
# ChangeVendorPrices и VendorDealTrigger ("Vendor") и пропускает m_StartingItems класса.
SOURCE_HOLDERS = {
    "BlueprintLoot",                                     # сундуки на картах (по m_Area/ContainerName)
    "LootItemsPackFixed", "LootItemsPackFixedAndNotInPlayerInitialInventory",
    "LootItemsPackVariable", "LootRandomItem",           # лут юнитов и таблицы торговцев
    "TrashLootSettings",                                 # случайный «мусорный» лут
    "AddItemToPlayer", "AddItemsToCollection",
    "AddStartingEquipment",
    "KingdomActionGiveLoot", "AddPremiumReward",
    "ContextActionAddRandomTrashItem",
}
# Держатели, у которых источником служат только некоторые поля
SOURCE_FIELDS = {
    "CraftRoot": ("m_ScrollsItems[]", "m_PotionsItems[]"),  # что можно скрафтить; остальное — ингредиенты
    "BlueprintCharacterClass": ("m_StartingItems[]",),
    "BlueprintArchetype": ("m_StartingItems[]",),
    "BlueprintGlobalMapPoint": ("Loot[].m_Item", "Ingredients[].Ingredient"),
    "BlueprintRoot": ("m_CoinItem", "SystemMechanics.m_GoldCoin"),
}
# DLC-подземелье. BlueprintDungeonLoot — не всегда пул лута: DungeonLootExclude (~2800
# предметов) и DungeonLootVendorExclude — списки исключений, часть списков — заготовки
# для сборки в редакторе (Filter.m_LootInclude). Пулом считается только список, на
# который ссылается что-то кроме этих редакторских полей: BlueprintDungeonRoot.m_Loot,
# сундук Бесмары, DungeonAddLootToVendor. Остальные списки — LIST: в DungeonLootExclude
# сидят вообще все уникальные предметы, и забытые, и кампанийные, так что это не
# признак ни того, ни другого (сверка с предметами Kingmaker из SparsSorcerousSundries:
# 30 из 40 упоминаются только там).
DUNGEON_HOLDERS = {"BlueprintDungeonIslandRewardLoot", "BoonLogicItem"}
DUNGEON_POOL_FIELDS = ("m_Items[]", "OptionalItems[].m_Item")
DUNGEON_EDITOR_FIELDS = {"Filter.m_LootExclude[]", "Filter.m_LootInclude[]", "m_LootIncompatible[]"}
NATURAL_FIELDS = ("Body.m_AdditionalLimbs[]", "Body.m_AdditionalSecondaryLimbs[]", "Body.m_EmptyHandWeapon")
LINK_FIELDS = {
    ("BlueprintItemWeapon", "m_SecondWeapon"), ("BlueprintItemShield", "m_ArmorComponent"),
    ("BlueprintItemShield", "m_WeaponComponent"), ("ItemPolymorph", "m_PolymorphItems[]"),
    ("ItemDlcRestriction", "m_ChangeTo"),
}
MECHANIC_HOLDERS = {
    "Polymorph", "AbilityDeliverProjectile", "AbilityDeliverTouch", "AbilityDeliverClashingRocks",
    "EmptyHandWeaponOverride", "AddAdditionalLimb", "AddAdditionalLimbIfHasFact", "AddKineticistBlade",
    "AddCalculatedWeapon", "SetChargeWeapon", "AddSecondaryAttacks", "FastBombs", "AddMaskOfRazmiry",
    "BlueprintCategoryDefaults", "CommandEquipWeaponTemporally", "CommandEquipItemsTemporally",
}
# Запасной вариант для держателей, которых нет в таблицах выше (всплывут в новой версии игры)
FALLBACK_MARKERS = ("Loot", "AddItem", "GiveItem", "Reward")

TEST_DIRS = {"qa", "test", "tests", "fxtest", "debug", "cheats"}
# Тестовые юниты лежат и вне тестовых папок: EmberTestLevel16, Test_TrollBite_Hudge.
# С заглавной T — чтобы не цеплять Contest и Testament; TestOf — сюжетное (21_TestOfStarstone).
TEST_NAME = re.compile(r"(^|_)Test(?!Of)|Test(Leve|\d|_|$)")  # Leve — у Owlcat есть WoljifTestLeve13


def is_test_path(rel):
    parts = rel.split("/")
    name = os.path.splitext(parts[-1])[0]
    return any(p.lower() in TEST_DIRS for p in parts[:-1]) or bool(TEST_NAME.search(name))


# Автотесты QA (Clockwork, Arbiter): в обычной игре не выполняются
TEST_TYPES = {"BlueprintClockworkScenario", "BlueprintClockworkScenarioPart",
              "BlueprintArbiterInstruction", "BlueprintArbiterRoot"}
# Пресет зоны применяется целиком (спутники, персонаж, выданные вещи), только когда с него
# начинают игру: в обычной игре это старт кампании и новая игра. m_DefaultPreset локации —
# отладочный «прыжок в локацию» (GameStarter, QA Arbiter); подземелье DLC3 берёт из него лишь
# точку входа. Поэтому ссылки из прочих пресетов — не живые: так на отладочных прегенератах
# (CameliaPregenLevel13, MountTestCharacter_*) держалась половина NPC_ONLY.
START_PRESET_FIELDS = {("BlueprintCampaign", "m_StartGamePreset"), ("BlueprintRoot", "m_NewGamePreset")}


def start_presets(bps, edges):
    return {d for s, d, h, f in edges if s in bps and (bps[s][0], f) in START_PRESET_FIELDS}


PRESET_TYPES = {"BlueprintAreaPreset", "BlueprintSettlementAreaPreset"}


def is_live_referrer(bps, s, starts):
    """Ссылка из этого блюпринта считается в обычной игре — не тест, не QA, не отладочный пресет."""
    t, rel = bps[s][0], bps[s][1]
    if is_test_path(rel) or t in TEST_TYPES:
        return False
    return t not in PRESET_TYPES or s in starts


# Ссылки на NPC, которые не ставят его туда, где его можно убить и обыскать или взять в отряд:
# реплики (говорящий, слушатель), условия и проверки, баркбантеры, копии SummonUnitCopy
# (по коду они Unlootable) и армии крестового похода (в тактических боях лута нет). Чёрный,
# а не белый список — чтобы незнакомый вид ссылки в новой версии игры считался ставящим
# и не объявлял NPC мёртвым зря.
NON_PLACING_UNIT_HOLDERS = {
    "BlueprintCue", "BlueprintBarkBanter", "BlueprintCompanionStory", "BlueprintCookingRecipe",
    "CompanionInParty", "CompanionIsDead", "UnitWithBlueprintExists", "PartyUnitByNumber", "RandomPartyUnit",
    "ContextConditionTargetIsBlueprint", "LocationRestriction", "UnitHealthTrigger", "SpawnUnitTrigger",
    "UnitBlueprint", "PretendUnit", "Polymorph", "Unrecruit", "KeepCompanionHidden",
    "EtudeBracketSetCompanionPosition", "ReplaceFeature", "FillSharedVendorTable", "SummonUnitCopy",
    "BlueprintArmyPreset", "BlueprintArmyLeader", "KingdomRoot", "KingdomUnitsGrowthIncrease",
    "KingdomTacticalArmyFeature", "AddTacticalArmyFeature", "BuildingUnitGrowthIncrease",
    "UnlockUnitsGrowth", "ContextActionSummonTacticalSquad", "TacticalCombatRider",
}
NON_PLACING_UNIT_FIELDS = {("BlueprintDungeonArmy", "m_ExcludeUnits[]"), ("AddFacts", "Dummy")}


def places_unit(holder, field):
    return holder not in NON_PLACING_UNIT_HOLDERS and (holder, field) not in NON_PLACING_UNIT_FIELDS


def classify(holder, field, referrer_type, referrer_is_item, live_dungeon_pool):
    if holder in SOURCE_HOLDERS:
        return SOURCE
    if holder == "BlueprintDungeonLoot":
        return DUNGEON if live_dungeon_pool and field in DUNGEON_POOL_FIELDS else LIST
    if holder == "BlueprintDungeonRoot":
        return LIST  # m_CarryOverItemsBlacklist — что нельзя унести из подземелья
    if holder in DUNGEON_HOLDERS:
        return DUNGEON
    if holder in SOURCE_FIELDS:
        return SOURCE if field in SOURCE_FIELDS[holder] else CHECK
    if field.endswith("m_ShardItem") or (holder, field) in LINK_FIELDS:
        return LINK
    if holder in MECHANIC_HOLDERS:
        return MECHANIC
    if referrer_type == "BlueprintUnit" and holder == "BlueprintUnit":
        if field in NATURAL_FIELDS:
            return NATURAL
        if field.startswith("Body.") or field == "m_StartingInventory[]":
            return NPC
    if holder == "BlueprintSharedVendorTable" or holder == "BlueprintUnitLoot":
        return SOURCE
    if any(m in holder for m in FALLBACK_MARKERS):
        return SOURCE
    if referrer_is_item and holder == referrer_type:
        return LINK
    return CHECK


# Типы источников, для которых «ноль входящих ссылок» действительно значит «недостижим».
# Сундуки (BlueprintLoot), юниты, ActionsHolder и этюды подключаются из сцен или
# ссылаются на родителя сами, так что у них ноль входящих — норма.
ORPHAN_CAPABLE = {"BlueprintCue", "BlueprintAnswer", "BlueprintCheck", "BlueprintUnitLoot",
                  "BlueprintSharedVendorTable", "BlueprintKingdomProject", "BlueprintCrusadeEvent"}

# ---------------------------------------------------------------- вердикты

VERDICTS = [
    ("NO_REFS", "Ни один блюпринт не ссылается на предмет, кроме служебных списков DLC-подземелья "
                "(в DungeonLootExclude перечислены все уникальные предметы подряд). Главные кандидаты"),
    ("TEST_ONLY", "Упоминается только в тестовом контенте: папки QA и Test, тестовые юниты, автотесты "
                  "Clockwork и Arbiter, отладочные пресеты зон"),
    ("NO_SOURCE", "Ссылки есть, но только из условий, проверок, удаления, цен торговцев — выдачи не видно"),
    ("SOURCE_ORPHANED", "Источник есть, но мёртвый: сундук не стоит ни на одной карте, NPC нигде не расставлен, "
                        "на таблицу торговца или реплику ничто не ссылается. Среди таких таблиц много наследства Kingmaker"),
    ("ITEM_LINK_ONLY", "Упоминается только другими предметами, и те сами недоступны"),
    ("NPC_ONLY", "Только в экипировке или инвентаре NPC, который расставлен на карте или вызывается: "
                 "выпадает с трупа, если этого NPC можно убить"),
    ("DUNGEON_ONLY", "Выпадает только в DLC-подземелье «Сокровища Полуночных островов»; в кампании источника не видно"),
]
MINOR_VERDICTS = {  # в список не выводятся, только в сводку
    "MECHANIC": "часть механики способности, баффа, полиморфа — не предмет для игрока",
    "VIA_ITEM": "доступен через другой предмет (двойное оружие, полиморф, осколок)",
    "HAS_SOURCE": "есть обычный источник получения",
}


# Стоит ли источник хоть на одной карте
PLACED, UNKNOWN, NOT_PLACED = "placed", "unknown", "not_placed"


class Placement:
    """Расстановка сундуков, NPC и прочих источников по сценам карт.

    Сундук (BlueprintLoot) и источник из ORPHAN_CAPABLE живы, если упомянуты в сцене или
    на них ссылается живой блюпринт; ссылка от NPC засчитывается, только если сам NPC
    расставлен. NPC расставлен, если упомянут в сцене или на него есть живая ставящая ссылка
    (призыв, спаун, случайная встреча, вербовка — всё, кроме NON_PLACING_UNIT_HOLDERS).

    Сцены DLC ставятся вместе с DLC и могут отсутствовать на диске. Имя сцены DLC
    начинается с номера DLC («DLC3_...»); DLC установлено, если на диске есть хоть одна
    его сцена. Сцены неустановленного DLC — «неизвестно», и вердикт не меняется: сундук —
    если это сцена его локации (m_Area), NPC — если не установлено хоть одно DLC (базового
    юнита могли расставить и в DLC-сцене). Отсутствующая сцена установленного DLC или
    кампании — вырезанная локация (DLC3/!Obsolete, этажи ритуального дома DLC6), её
    содержимое мертво. Без сцен вовсе (нет lz4) всё считается расставленным — как было
    до проверки сцен.
    """

    def __init__(self, bps, edges, scenes, starts):
        self.bps = bps
        self.scenes = scenes
        self.placing = collections.Counter()  # живые ссылки на NPC, которые ставят его в мир или в отряд
        self.live_non_unit = collections.Counter()
        self.unit_refs = collections.defaultdict(set)
        self.loot_area = {}
        for src, dst, holder, field in edges:
            s = bps.get(src)
            if s is None:
                continue
            if s[0] == "BlueprintLoot" and field == "m_Area":
                self.loot_area[src] = dst
            if is_live_referrer(bps, src, starts):
                if places_unit(holder, field):
                    self.placing[dst] += 1
                if s[0] == "BlueprintUnit":
                    self.unit_refs[dst].add(src)
                else:
                    self.live_non_unit[dst] += 1
        on_disk = scenes["on_disk"] if scenes else set()
        self.installed_dlcs = {n.split("_", 1)[0] for n in on_disk if n.startswith("dlc")}
        self.missing_dlc_scenes = sorted({
            v[3]["scene"] for v in bps.values()
            if v[0] in AREA_TYPES and v[3] and v[3].get("scene") and self.dlc_not_installed(v[3]["scene"])
        }) if scenes else []
        self._units = {}

    def dlc_not_installed(self, scene):
        """Сцены нет на диске, потому что её DLC не установлено (а не потому, что локацию вырезали)."""
        s = scene.lower()
        return (self.scenes is not None and s.startswith("dlc") and s not in self.scenes["on_disk"]
                and s.split("_", 1)[0] not in self.installed_dlcs)

    def unit(self, u):
        if u not in self._units:
            if self.scenes is None or u in self.scenes["guids"] or self.placing[u] > 0:
                self._units[u] = PLACED
            else:
                self._units[u] = UNKNOWN if self.missing_dlc_scenes else NOT_PLACED
        return self._units[u]

    def source(self, x):
        t = self.bps[x][0]
        if t == "BlueprintUnit":
            return self.unit(x)
        if t != "BlueprintLoot" and t not in ORPHAN_CAPABLE:
            return PLACED
        if self.scenes is not None and x in self.scenes["guids"]:
            return PLACED
        if self.live_non_unit[x] > 0:
            return PLACED
        units = {self.unit(u) for u in self.unit_refs[x]}
        if PLACED in units:
            return PLACED
        if UNKNOWN in units:
            return UNKNOWN
        if t == "BlueprintLoot":
            if self.scenes is None:
                return PLACED  # без сцен сундук считаем стоящим, как раньше
            area = self.bps.get(self.loot_area.get(x))
            scene = (area[3] or {}).get("scene", "") if area else ""
            if scene and self.dlc_not_installed(scene):
                return UNKNOWN
        return NOT_PLACED


def analyze(graph):
    bps, edges = graph["bps"], graph["edges"]
    items = {g: v for g, v in bps.items() if is_item_type(v[0])}
    starts = start_presets(bps, edges)
    place = Placement(bps, edges, graph.get("scenes"), starts)

    refs_to_item = collections.defaultdict(list)
    live_dungeon_pools = set()
    for src, dst, holder, field in edges:
        s = bps.get(src)
        # Удалённые в редакторе (Meta.ShadowDeleted) блюпринты игра грузит как обычные —
        # флага в рантайме нет, — так что и ссылки из них живые, как в моде
        live = s is not None and is_live_referrer(bps, src, starts)
        if live and dst in bps and bps[dst][0] == "BlueprintDungeonLoot" and field not in DUNGEON_EDITOR_FIELDS:
            live_dungeon_pools.add(dst)
        if dst in items and s is not None:
            refs_to_item[dst].append((src, holder, field, live))

    info = {}
    for g, (t, rel, deleted, extra) in items.items():
        kinds = collections.defaultdict(list)
        for src, holder, field, live in refs_to_item[g]:
            st = bps[src][0]
            kind = classify(holder, field, st, is_item_type(st), src in live_dungeon_pools)
            kinds[kind if live else "test"].append((src, holder, field))
        info[g] = kinds

    verdict = {}
    for g, kinds in info.items():
        # Порядок важен: живой источник перевешивает всё, пул подземелья и расставленный
        # NPC — мёртвые источники (предмет всё-таки добывается, пусть в DLC или с трупа).
        # «Неизвестно» (сцены DLC не установлены) считается живым: доказать смерть нечем.
        if any(place.source(s) != NOT_PLACED for s, _, _ in kinds.get(SOURCE, [])):
            verdict[g] = "HAS_SOURCE"
        elif kinds.get(DUNGEON):
            verdict[g] = "DUNGEON_ONLY"
        elif any(place.unit(s) != NOT_PLACED for s, _, _ in kinds.get(NPC, [])):
            verdict[g] = "NPC_ONLY"
        elif kinds.get(SOURCE) or kinds.get(NPC):
            verdict[g] = "SOURCE_ORPHANED"
        elif kinds.get(LINK):
            verdict[g] = "ITEM_LINK_ONLY"  # уточняется ниже по доступности ссылающегося предмета
        elif kinds.get(MECHANIC) or kinds.get(NATURAL):
            verdict[g] = "MECHANIC"
        elif kinds.get(CHECK):
            verdict[g] = "NO_SOURCE"
        elif kinds.get("test"):
            verdict[g] = "TEST_ONLY"
        else:
            verdict[g] = "NO_REFS"

    # Предмет, на который ссылается доступный предмет (вторая половина двойного оружия,
    # форма полиморфа), доступен вместе с ним. Цепочки короткие, но проходим до неподвижной точки.
    obtainable = {"HAS_SOURCE", "DUNGEON_ONLY", "NPC_ONLY", "VIA_ITEM"}
    changed = True
    while changed:
        changed = False
        for g, v in verdict.items():
            if v == "ITEM_LINK_ONLY" and any(verdict.get(s) in obtainable for s, _, _ in info[g][LINK]):
                verdict[g] = "VIA_ITEM"
                changed = True

    return items, info, verdict, place


# ---------------------------------------------------------------- отбор и вывод

EQUIPMENT_SIMPLE = ("BlueprintItemEquipmentBelt", "BlueprintItemEquipmentFeet", "BlueprintItemEquipmentGlasses",
                    "BlueprintItemEquipmentGloves", "BlueprintItemEquipmentHead", "BlueprintItemEquipmentNeck",
                    "BlueprintItemEquipmentRing", "BlueprintItemEquipmentShirt", "BlueprintItemEquipmentShoulders",
                    "BlueprintItemEquipmentWrist")
TYPE_RU = {
    "BlueprintItemWeapon": "оружие", "BlueprintItemArmor": "броня", "BlueprintItemShield": "щит",
    "BlueprintItemEquipmentBelt": "пояс", "BlueprintItemEquipmentFeet": "обувь",
    "BlueprintItemEquipmentGlasses": "очки", "BlueprintItemEquipmentGloves": "перчатки",
    "BlueprintItemEquipmentHead": "голова", "BlueprintItemEquipmentNeck": "шея",
    "BlueprintItemEquipmentRing": "кольцо", "BlueprintItemEquipmentShirt": "рубашка",
    "BlueprintItemEquipmentShoulders": "плащ", "BlueprintItemEquipmentWrist": "наручи",
    "BlueprintItemEquipmentHandSimple": "в руку", "BlueprintItemEquipmentUsable": "расходник",
    "BlueprintItem": "прочее", "BlueprintItemNote": "записка", "BlueprintItemKey": "ключ",
    "BlueprintIngredient": "ингредиент", "BlueprintItemThiefTool": "воровской инструмент",
    "BlueprintHiddenItem": "скрытый",
}
KIND_RU = {SOURCE: "источник", DUNGEON: "DLC-подземелье", NPC: "NPC", NATURAL: "естеств.", LINK: "предмет",
           MECHANIC: "механика", CHECK: "проверка", LIST: "служебный список", "test": "тест"}


def load_localization():
    loc_dir = os.path.join(env("WOTR_PATH"), "Wrath_Data", "StreamingAssets", "Localization")
    out = {}
    for lang in ("ruRU", "enGB"):
        with open(os.path.join(loc_dir, lang + ".json"), encoding="utf-8-sig") as f:
            out[lang] = json.load(f)["strings"]
    return out


def clean_text(s):
    # Разметка игры вида {g|Encyclopedia:...}текст{/g} в названиях не нужна
    s = re.sub(r"\{[^}]*\}", "", s or "")
    return " ".join(s.split())


def md_cell(s):
    # В комментариях разработчиков бывают одиночные \r — они рвут строку таблицы не хуже \n
    return re.sub(r"\s*[\r\n]+\s*", " ", str(s)).replace("|", "\\|")


def read_marks(path):
    """Ручные «Статус» и «Заметка» из существующего ITEMS.md, по GUID."""
    marks = {}
    if not os.path.exists(path):
        return marks
    guid_re = re.compile(r"`([0-9a-f]{32})`")
    in_marks_table = False
    with open(path, encoding="utf-8") as f:
        for line in f:
            # Пометки есть только в таблицах, где первая колонка — «Статус». В остальных
            # (например, «Известные предметы вне списка») первая колонка — имя, и приняв её
            # за статус, скрипт плодил бы мнимые пометки при каждой перегенерации.
            if not line.startswith("|"):
                in_marks_table = False
                continue
            if line.startswith("| Статус |"):
                in_marks_table = True
                continue
            if not in_marks_table:
                continue
            m = guid_re.search(line)
            if not m:
                continue
            cells = [c.strip() for c in re.split(r"(?<!\\)\|", line.strip())[1:-1]]
            # Нетронутые строки («?» без заметки) переносить незачем — иначе всё, что
            # выпало из списка после уточнения правил, осело бы в «Выбыли» мёртвым грузом
            if len(cells) >= 2 and (cells[0] not in ("?", "") or cells[-1]):
                marks[m.group(1)] = (cells[0], cells[-1])
    return marks


def read_known(path):
    """tools/known_items.txt: GUID → подпись. Предметы, про которые уже известно, что они забыты."""
    known = {}
    if os.path.exists(path):
        with open(path, encoding="utf-8") as f:
            for line in f:
                m = re.match(r"^([0-9a-f]{32})\s+(.*)$", line.strip())
                if m:
                    known[m.group(1)] = m.group(2)
    return known


# ---------------------------------------------------------------- уникальность

PLUS_N = re.compile(r"\+\s?\d")
# Слова, которые вместе с названием типа дают типовой предмет: «Cold Iron Longsword»,
# «Adamantine Chainmail», «Rusty Breastplate». Уникальные «Longbow of Erastil» или
# «Death Crusher's Full Plate» тоже содержат название типа, поэтому сравнение — на
# точное совпадение после снятия этих слов, а не на вхождение.
GENERIC_WORDS = ("cold iron", "adamantine", "mithral", "alchemical silver", "silver", "darkwood",
                 "dragonhide", "composite", "rusty", "rotten", "standard")


def generic_reason(name, type_names):
    """Почему предмет типовой, или None, если у него своё имя. name — английское имя."""
    low = name.lower()
    if PLUS_N.search(low):
        return "+N"
    if "masterwork" in low:
        return "masterwork"
    base = low
    stripped = True
    while stripped:
        stripped = False
        for w in GENERIC_WORDS:
            if base.startswith(w + " "):
                base, stripped = base[len(w) + 1:], True
    if base in type_names or low in type_names:
        return "материал + тип"
    return None


PLACEMENT_NOTE = {NOT_PLACED: " — нигде не стоит", UNKNOWN: " — сцены DLC не установлены", PLACED: ""}


def describe_refs(bps, refs, limit=3, placement=None):
    """placement(src) → PLACED/UNKNOWN/NOT_PLACED; для источников и NPC помечает мёртвых."""
    parts = []
    for src, holder, field in refs[:limit]:
        name = os.path.splitext(os.path.basename(bps[src][1]))[0]
        where = holder if holder == bps[src][0] else f"{bps[src][0]} → {holder}"
        note = PLACEMENT_NOTE[placement(src)] if placement else ""
        parts.append(f"{name} ({where}.{field}){note}")
    if len(refs) > limit:
        parts.append(f"и ещё {len(refs) - limit}")
    return "; ".join(parts)


def build(graph):
    bps = graph["bps"]
    items, info, verdict, place = analyze(graph)
    placement_of = {SOURCE: place.source, NPC: place.unit}
    loc = load_localization()
    marks = read_marks(OUT_MD)

    def name_of(g, lang):
        k = items[g][3].get("name_key")
        return clean_text(loc[lang].get(k, "")) if k else ""

    def type_bp(g):
        # Тип оружия/брони; у щита — тип его бронекомпонента
        extra = items[g][3]
        t = extra.get("type")
        if not t and extra.get("armor_component") in items:
            t = items[extra["armor_component"]][3].get("type")
        return (bps.get(t) or (None, None, None, None))[3] or {}

    def type_names(g):
        return {clean_text(loc["enGB"].get(k, "")).lower() for k in type_bp(g).get("name_keys", [])} - {""}

    known = read_known(KNOWN_TXT)

    # Отбор: экипировка и «прочие» расходники (колчаны и т. п.; без зелий, свитков, жезлов),
    # не удалённая, не тестовая, не естественное оружие, с собственным именем и не типовая.
    selected, skipped = [], collections.Counter()
    skipped_known = {}
    for g, (t, rel, deleted, extra) in items.items():
        equipment = t in ("BlueprintItemWeapon", "BlueprintItemArmor", "BlueprintItemShield",
                          "BlueprintItemEquipmentHandSimple") + EQUIPMENT_SIMPLE
        other_usable = t == "BlueprintItemEquipmentUsable" and extra.get("usable_type") == "Other"
        en, ru = name_of(g, "enGB"), name_of(g, "ruRU")
        if not (equipment or other_usable):
            reason = "не экипировка (зелья, свитки, жезлы, ключи, записки, прочее)"
        elif is_test_path(rel):
            reason = "тестовый"
        elif t == "BlueprintItemWeapon" and type_bp(g).get("natural"):
            reason = "естественное оружие"
        elif t == "BlueprintItemWeapon" and os.path.basename(rel).startswith("Trap"):
            reason = "оружие ловушек"  # Traps/TrapDagger_LvlNN, «Шипы» — 30 штук без ссылок
        elif not (en or ru):
            reason = "без собственного имени"
        else:
            reason = generic_reason(en or ru, type_names(g))
            reason = reason and "типовой: " + reason
        if reason:
            skipped[reason] += 1
            if g in known:
                skipped_known[g] = reason
        else:
            selected.append(g)

    by_verdict = collections.defaultdict(list)
    for g in selected:
        by_verdict[verdict[g]].append(g)

    game_version = ""
    try:
        with open(os.path.join(env("WOTR_PATH"), "Wrath_Data", "StreamingAssets", "Version.info"), encoding="utf-8") as f:
            game_version = f.read().split()[-1]
    except OSError:
        pass

    known_listed = [g for g in known if g in set(selected) and verdict[g] in dict(VERDICTS)]

    L = []
    L.append("# Предметы-кандидаты")
    L.append("")
    L.append("Рабочий список **уникальных** предметов (со своим именем), у которых в блюпринтах не видно "
             "способа получения. Собран офлайн по дампу блюпринтов скриптом `tools/build_items_list.py` "
             f"({datetime.date.today():%Y-%m-%d}, игра {game_version or '?'}); те же правила, что у скана "
             "из игры, но без запуска игры.")
    L.append("")
    L.append("**Как с ним работать.** Колонки «Статус» и «Заметка» — ручные: скрипт при перегенерации "
             "переносит их по GUID и ничего не затирает. Статусы: `?` — не проверено, `забыт` — "
             "подтверждено, что в игре не встречается, `есть` — нашёлся в игре (ложное срабатывание; в "
             "заметку — где), `мусор` — служебный или неинтересный.")
    L.append("")
    scenes = graph.get("scenes")
    if scenes is None:
        L.append("**Сцены карт не читались** (нет модуля `lz4`: `python -m pip install lz4`): сундуки и NPC "
                 "считаются стоящими на картах, даже если их там нет.")
    else:
        L.append(f"**Сцены карт учтены**: в сценах упомянуто {len(scenes['guids'])} блюпринтов. Сундук, таблица "
                 "торговца или NPC, которых нет ни на одной карте и на которые ничто живое не ссылается, "
                 "помечены «нигде не стоит» и источником не считаются.")
        if place.missing_dlc_scenes:
            L.append("")
            L.append(f"**⚠ На диске нет {len(place.missing_dlc_scenes)} сцен DLC** — DLC не установлены. "
                     "Сундуки из этих локаций и все NPC, которых не нашлось на картах, помечены «сцены DLC "
                     "не установлены» и считаются стоящими: проверить их нечем. Установите DLC и "
                     "перегенерируйте список.")
    L.append("")
    L.append(f"**SSS** у названия — предмет из `tools/known_items.txt`: его уже добавляет в игру мод "
             f"[SparsSorcerousSundries](https://github.com/TheSparhawk/SparsSorcerousSundries) как оставшийся "
             f"в файлах и недоступный в основной кампании. Таких в списке {len(known_listed)} из {len(known)}; "
             f"остальные добываются хотя бы в DLC или отсеяны фильтром (см. в конце).")
    L.append("")
    L.append("**«удалён в редакторе»** у названия — в дампе у блюпринта стоит `Meta.ShadowDeleted`. Игра "
             "такого флага не знает и грузит блюпринт как обычный, так что предмет тоже лежит в файлах.")
    L.append("")
    L.append("**Откуда предмет.** `PF2` в пути блюпринта (строка под его именем) — предмет сделан для WotR. "
             "Папки без `PF2` (`Artisan`, `Unique/Chapter2`, `LateChapters`, …) — часто наследство Kingmaker; "
             "все известные забытые предметы SSS — оттуда. Поэтому внутри каждого раздела такие предметы "
             "идут первыми.")
    L.append("")
    L.append("## Сводка")
    L.append("")
    L.append("| Вердикт | Предметов | Что значит |")
    L.append("|---|---|---|")
    for v, desc in VERDICTS:
        L.append(f"| [{v}](#{v.lower()}) | {len(by_verdict[v])} | {desc} |")
    for v, desc in MINOR_VERDICTS.items():
        L.append(f"| {v} | {len(by_verdict[v])} | {desc} — в список не выводятся |")
    L.append("")
    L.append("Не рассматривались: " + ", ".join(f"{k} — {n}" for k, n in skipped.most_common()) + ".")
    L.append("")
    L.append("В «Где упоминается»: имя ссылающегося блюпринта, затем тип держателя ссылки и поле. "
             "`BlueprintCue → AddItemToPlayer.m_ItemToGive` — реплика выдаёт предмет экшеном.")

    for v, desc in VERDICTS:
        rows = sorted(by_verdict[v], key=lambda g: ("PF2" in items[g][1], items[g][0],
                                                   -(items[g][3].get("cost") or 0), name_of(g, "ruRU")))
        L.append("")
        L.append(f"## {v}")
        L.append("")
        L.append(f"{desc}. Предметов: {len(rows)}.")
        if not rows:
            continue
        L.append("")
        L.append("| Статус | Предмет | Тип | Цена | Где упоминается | Блюпринт | GUID | Заметка |")
        L.append("|---|---|---|---|---|---|---|---|")
        for g in rows:
            t, rel, _, extra = items[g]
            ru, en = name_of(g, "ruRU"), name_of(g, "enGB")
            title = f"**{ru or en}**" + (f"<br>{en}" if ru and en and en != ru else "")
            if extra.get("notable"):
                title += " ★"
            if g in known:
                title += " · SSS"
            if items[g][2]:
                title += " · удалён в редакторе"
            kinds = info[g]
            refs = []
            for k in (SOURCE, DUNGEON, NPC, LINK, CHECK, MECHANIC, NATURAL, LIST, "test"):
                if kinds.get(k):
                    refs.append(f"*{KIND_RU[k]}:* " + describe_refs(bps, kinds[k], placement=placement_of.get(k)))
            where = "<br>".join(refs) or "—"
            bp = f"{os.path.splitext(os.path.basename(rel))[0]}<br><sub>{os.path.dirname(rel)}</sub>"
            if extra.get("comment"):
                bp += f"<br><sub>комментарий: {extra['comment']}</sub>"
            status, note = marks.get(g, ("?", ""))
            cells = [status, title, TYPE_RU.get(t, t), extra.get("cost") or 0, where, bp, f"`{g}`", note]
            L.append("| " + " | ".join(md_cell(c) for c in cells) + " |")

    # Сверка с заведомо забытыми предметами: каждый, кто не попал в список, — либо
    # правило стоит поправить, либо у предмета действительно есть источник (обычно DLC)
    known_out = [g for g in known if g not in known_listed]
    if known_out:
        L.append("")
        L.append("## Известные предметы вне списка")
        L.append("")
        L.append("Предметы из `tools/known_items.txt`, которые не попали ни в один вердикт выше, и почему.")
        L.append("")
        L.append("| Предмет | Почему не в списке | Где упоминается | GUID |")
        L.append("|---|---|---|---|")
        for g in known_out:
            if g not in items:
                why, where = "нет в дампе", "—"
            else:
                why = skipped_known.get(g) or f"вердикт {verdict[g]}"
                where = "<br>".join(f"*{KIND_RU[k]}:* " + describe_refs(bps, info[g][k], placement=placement_of.get(k))
                                    for k in (SOURCE, DUNGEON, NPC, LINK) if info[g].get(k)) or "—"
            L.append("| " + " | ".join(md_cell(c) for c in (known[g], why, where, f"`{g}`")) + " |")

    lost = [g for g in marks if g not in set(selected) or verdict.get(g) not in dict(VERDICTS)]
    if lost:
        L.append("")
        L.append("## Выбыли из списка")
        L.append("")
        L.append("Были в прошлой версии списка, теперь не попадают ни в один вердикт выше "
                 "(классификация уточнилась или изменился дамп). Ручные пометки сохранены здесь.")
        L.append("")
        L.append("| Статус | GUID | Вердикт сейчас | Заметка |")
        L.append("|---|---|---|---|")
        for g in lost:
            status, note = marks[g]
            L.append(f"| {md_cell(status)} | `{g}` | {verdict.get(g, 'нет в дампе')} | {md_cell(note)} |")

    with open(OUT_MD, "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(L) + "\n")

    print(f"Записан {OUT_MD}")
    for v, _ in VERDICTS:
        print(f"  {v}: {len(by_verdict[v])}")
    for v in MINOR_VERDICTS:
        print(f"  ({v}: {len(by_verdict[v])})")
    print(f"Известных забытых в списке: {len(known_listed)} из {len(known)}")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--cache", help="pickle с графом ссылок: взять, если есть, иначе сохранить после прохода")
    args = ap.parse_args()

    dirty = False
    if args.cache and os.path.exists(args.cache):
        with open(args.cache, "rb") as f:
            graph = pickle.load(f)
        print(f"Граф взят из кэша {args.cache}")
    else:
        graph = scan_dump()
        dirty = True

    # Сцены перечитываются, когда меняется набор бандлов (например, поставили DLC)
    fingerprint = scenes_fingerprint()
    cached = graph.get("scenes")
    if cached is None or cached.get("fingerprint") != fingerprint:
        scenes = scan_scenes(set(graph["bps"]))
        if scenes is not None:
            scenes["fingerprint"] = fingerprint
        graph["scenes"] = scenes
        dirty = dirty or scenes is not None
    else:
        print("Сцены взяты из кэша")

    if args.cache and dirty:
        with open(args.cache, "wb") as f:
            pickle.dump(graph, f, protocol=pickle.HIGHEST_PROTOCOL)
    build(graph)


if __name__ == "__main__":
    main()
