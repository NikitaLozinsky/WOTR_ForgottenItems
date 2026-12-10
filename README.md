[English](#english) | [Русский](#русский)

---

<a id="english"></a>

# ForgottenItems

A **Unity Mod Manager (UMM)** mod and offline blueprint/scene analysis toolkit for **Pathfinder: Wrath of the Righteous**.

## What This Project Is

Many unique pieces of equipment exist inside the game files of *Pathfinder: Wrath of the Righteous* without any way to obtain them during the main campaign—such as leftover items from *Pathfinder: Kingmaker*, unfinished artisan drafts, items placed on unreferenced vendor tables, or loot containers never placed on any map.

**ForgottenItems** solves this in two parts:
1. **Item Restorer (`ForgottenItems/ItemRestorer.cs`)**: Injects confirmed forgotten items into chapter-appropriate merchant tables (`BlueprintSharedVendorTable`) at runtime via a Harmony patch on `BlueprintsCache.Init`. Currently includes 4 starter items in Chapter 1 (Defender's Heart) for initial testing.
2. **Blueprint & Scene Scanner (`ForgottenItems/` mod & `tools/build_items_list.py`)**: Scans all game blueprints (via `ResourcesLibrary.BlueprintsCache` in-game or the JSON blueprint dump offline) together with map scene bundles (`Bundles\*.scenes`, UnityFS LZ4, where 16,389 blueprints are referenced) to identify unique equipment lacking a valid acquisition source.

For the full per-item catalog with GUIDs and manual verification notes, see [ITEMS.md](ITEMS.md). For mod build and usage details, see [ForgottenItems/README.md](ForgottenItems/README.md).

## How Classification Works

1. Filters out non-equipment (potions, scrolls, wands, keys, notes) and generic items (unnamed items, `+N`, `Masterwork`, `material + type`, natural weapons, trap weapons, test-prefixed items).
2. Walks every blueprint reference graph and classifies each reference pair (`holder + field`) as a source (loot, vendor, reward, class starting gear), DLC dungeon pool, NPC equipment, item-to-item link, ability mechanic, check/condition/removal, or service list (e.g. `DungeonLootExclude`).
3. Cross-checks chests, vendor tables, cues, and NPCs against map scenes (`.scenes`) to filter out orphaned sources that exist in blueprints but are never spawned or referenced in any live location.
4. Outputs candidates sorted by verdict into [ITEMS.md](ITEMS.md) (offline) or a CSV report (in-game).

## Data Summary

Snapshot from [ITEMS.md](ITEMS.md) (generated `2026-09-27`, game version `2.7.0`, 16,389 blueprints matched in map scenes):

### Candidate Verdicts (`665` items in `ITEMS.md`)

| Verdict | Total | Forgotten (`забыт`) | In-Game (`есть`) | Junk (`мусор`) | Unverified (`?`) | Description |
|---|---:|---:|---:|---:|---:|---|
| `NO_REFS` | 389 | 376 | 0 | 13 | 0 | No blueprint references except DLC dungeon service lists (`DungeonLootExclude`). Primary candidates |
| `TEST_ONLY` | 24 | 24 | 0 | 0 | 0 | Referenced only in QA/Test folders, automated tests (`Clockwork`, `Arbiter`), or debug area presets |
| `NO_SOURCE` | 16 | 15 | 0 | 1 | 0 | Referenced only in checks, conditions, removals, or vendor pricing—no acquisition path |
| `SOURCE_ORPHANED` | 63 | 62 | 0 | 1 | 0 | Has a source blueprint, but it is dead/unplaced (chest or NPC not on any map, unreferenced vendor table or cue) |
| `ITEM_LINK_ONLY` | 1 | 1 | 0 | 0 | 0 | Referenced only by other unobtainable items |
| `NPC_ONLY` | 26 | 5 | 18 | 3 | 0 | Only in equipped gear/inventory of placed or summoned NPCs (drops if the NPC can be killed) |
| `DUNGEON_ONLY` | 146 | 0 | 0 | 0 | 146 | Drops only in *The Treasure of the Midnight Isles* DLC dungeon; no main campaign source |
| **Total Candidates** | **665** | **483** | **18** | **18** | **146** | **All candidate items tracked for manual review** |

### Other Classified & Filtered Items

| Category | Count | Notes |
|---|---:|---|
| `HAS_SOURCE` | 1,190 | Unique equipment with a regular acquisition source (excluded from candidate list) |
| `VIA_ITEM` | 244 | Accessible via another item (double weapons, polymorphs, shards) |
| `MECHANIC` | 8 | Part of an ability, buff, or polymorph mechanic—not player loot |
| Filtered out before classification | 4,631 | Non-equipment (1,991), `+N` (1,148), unnamed (947), natural weapons (295), Masterwork (131), material + type (84), trap weapons (30), test filter (5) |
| Reference benchmark (`known_items.txt`) | 45 | Known forgotten items from [SparsSorcerousSundries](https://github.com/TheSparhawk/SparsSorcerousSundries): 41 in candidate list, 4 in `HAS_SOURCE` |
| Currently restored in mod (`ItemRestorer.cs`) | 4 | Chapter 1 Defender's Heart vendors (*Longbow of Erastil*, *Trollreaper*, *Blessed Signet*, *Knight's Helmet*) |

## Repository Structure

```text
WOTR_ForgottenItems/
├── ForgottenItems/          # C# UMM mod (scanner, scene parser, CSV writer, Harmony item restorer)
├── tools/                   # Offline Python blueprint analyzer & known_items.txt benchmark
├── ITEMS.md                 # Full candidate catalog with manual verification statuses & notes
├── AGENTS.md                # Development & environment guidelines
└── ForgottenItems.sln       # Visual Studio / Rider solution (net48)
```

---

<a id="русский"></a>

# ForgottenItems (Русская версия)

Мод для **Pathfinder: Wrath of the Righteous** под **Unity Mod Manager (UMM)** и набор инструментов для офлайн-анализа блюпринтов и сцен.

## О проекте

В файлах и памяти игры *Pathfinder: Wrath of the Righteous* хранится множество уникальных предметов экипировки, которые невозможно получить в основной кампании: наследие *Pathfinder: Kingmaker*, черновики ремесленников, предметы из неиспользуемых таблиц торговцев или сундуки, не расставленные ни на одной карте.

**ForgottenItems** решает эту задачу с помощью двух модулей:
1. **Восстановление предметов (`ForgottenItems/ItemRestorer.cs`)**: при загрузке игры добавляет подтверждённые забытые предметы в таблицы торговцев соответствующих глав (`BlueprintSharedVendorTable`) через Harmony-патч `BlueprintsCache.Init`. Сейчас для первичной проверки добавлены 4 предмета 1-й главы (Сердце Защитника).
2. **Сканер блюпринтов и сцен (мод `ForgottenItems/` и скрипт `tools/build_items_list.py`)**: сканирует все блюпринты игры (в памяти через `ResourcesLibrary.BlueprintsCache` или офлайн по JSON-дампу) вместе с бандлами сцен карт (`Bundles\*.scenes`, формат UnityFS LZ4, в сценах найдено 16 389 блюпринтов), чтобы выявить уникальную экипировку без способа получения.

Полный каталог кандидатов с GUID и ручными заметками находится в [ITEMS.md](ITEMS.md). Инструкция по сборке и запуску мода — в [ForgottenItems/README.md](ForgottenItems/README.md).

## Как устроена классификация

1. Отсеиваются предметы, не относящиеся к экипировке (зелья, свитки, жезлы, ключи, записки), а также типовые предметы (без собственного имени, `+N`, `Masterwork`, «материал + тип», естественное оружие, оружие ловушек, тестовые заготовки).
2. Обходится граф ссылок каждого блюпринта, и каждая пара «держатель + поле» классифицируется как источник получения (лут, торговец, награда, стартовые вещи класса), пул DLC-подземелья, экипировка NPC, связь с другим предметом, механика способности, проверка/удаление или служебный список (например, `DungeonLootExclude`).
3. Сундуки, таблицы торговцев, реплики и NPC проверяются по файлам сцен карт (`.scenes`), чтобы отсечь «мёртвые» источники, которых нет ни на одной карте и на которые ничто живое не ссылается.
4. Кандидаты, отсортированные по вердикту, сохраняются в [ITEMS.md](ITEMS.md) (при офлайн-анализе) или в CSV-отчёт (при сканировании из игры).

## Сводная таблица по данным

Срез из [ITEMS.md](ITEMS.md) (сформирован `2026-09-27`, версия игры `2.7.0`, в сценах карт учтено 16 389 блюпринтов):

### Вердикты кандидатов (`665` предметов в `ITEMS.md`)

| Вердикт | Всего | Забыт (`забыт`) | Есть в игре (`есть`) | Мусор (`мусор`) | Не проверен (`?`) | Описание |
|---|---:|---:|---:|---:|---:|---|
| `NO_REFS` | 389 | 376 | 0 | 13 | 0 | Нет ссылок, кроме служебных списков DLC-подземелья (`DungeonLootExclude`). Главные кандидаты |
| `TEST_ONLY` | 24 | 24 | 0 | 0 | 0 | Упоминается только в папках QA/Test, автотестах (`Clockwork`, `Arbiter`) или отладочных пресетах зон |
| `NO_SOURCE` | 16 | 15 | 0 | 1 | 0 | Ссылки есть только в проверках, условиях, удалении или ценах торговцев — выдачи нет |
| `SOURCE_ORPHANED` | 63 | 62 | 0 | 1 | 0 | Источник в блюпринтах есть, но мёртвый (сундук не стоит ни на одной карте, NPC нигде не расставлен, на таблицу торговца или реплику нет ссылок) |
| `ITEM_LINK_ONLY` | 1 | 1 | 0 | 0 | 0 | Упоминается только другими недоступными предметами |
| `NPC_ONLY` | 26 | 5 | 18 | 3 | 0 | Только в экипировке или инвентаре расставленного/вызываемого NPC (выпадает, если NPC можно убить) |
| `DUNGEON_ONLY` | 146 | 0 | 0 | 0 | 146 | Выпадает только в DLC-подземелье «Сокровища Полуночных островов»; источника в кампании не видно |
| **Итого кандидатов** | **665** | **483** | **18** | **18** | **146** | **Все кандидаты для ручной проверки** |

### Прочие классифицированные и отфильтрованные предметы

| Категория | Кол-во | Примечание |
|---|---:|---|
| `HAS_SOURCE` | 1 190 | Уникальная экипировка с обычным источником получения (в список кандидатов не выводится) |
| `VIA_ITEM` | 244 | Экипировка, доступная через другой предмет (двойное оружие, полиморф, осколок) |
| `MECHANIC` | 8 | Часть механики способности, баффа или полиморфа — не является предметом для игрока |
| Отфильтровано до классификации | 4 631 | Не относится к экипировке (1 991), `+N` (1 148), без собственного имени (947), естественное оружие (295), Masterwork (131), материал + тип (84), оружие ловушек (30), тестовые предметы (5) |
| Эталонный список (`known_items.txt`) | 45 | Известные забытые предметы из [SparsSorcerousSundries](https://github.com/TheSparhawk/SparsSorcerousSundries): 41 в списке кандидатов, 4 в `HAS_SOURCE` |
| Уже восстановлено в моде (`ItemRestorer.cs`) | 4 | Торговцы Сердца Защитника в 1-й главе (*Longbow of Erastil*, *Trollreaper*, *Blessed Signet*, *Knight's Helmet*) |

## Структура репозитория

```text
WOTR_ForgottenItems/
├── ForgottenItems/          # C#-мод под UMM (сканер, парсер сцен, CSV-отчёт, модуль восстановления на Harmony)
├── tools/                   # Офлайн-анализатор блюпринтов на Python и эталон known_items.txt
├── ITEMS.md                 # Полный каталог кандидатов со статусами ручной проверки и заметками
├── AGENTS.md                # Инструкция по окружению и разработке
└── ForgottenItems.sln       # Решение Visual Studio / Rider (net48)
```
