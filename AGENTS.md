# AGENTS.md — ForgottenItems

Инструкция для нейросетей и AI-агентов (Antigravity, Claude, Codex, Cursor и др.).

Мод для Pathfinder: Wrath of the Righteous под Unity Mod Manager (UMM).
Цель: найти в памяти и файлах игры экипировку, у которой нет способа получения в основной кампании («забытые предметы»), и восстановить её доступность для игрока.

Подробности о вердиктах и поведении сканера — в `ForgottenItems/README.md`.
Рабочий каталог кандидатов с ручными пометками — в `ITEMS.md`.

---

## 1. Пути: источник истины — переменные окружения

Разработка может вестись с разных машин и аккаунтов Windows.
**Пути никогда не хардкодятся в код, скрипты или .csproj — берутся строго из переменных окружения!**

| Что | Переменная | Кто её использует |
|---|---|---|
| Установленная игра | `WOTR_PATH` | `HintPath` всех ссылок и цель `DeployToGame` в `.csproj` |
| Декомпилированный `Assembly-CSharp` | `WOTR_DECOMPILED` | Только чтение (разведка по коду игры), в сборке не участвует |
| Блюпринты игры (JSON-дамп) | `WOTR_BLUEPRINTS` | Только чтение (офлайн-анализ) |

Корень репозитория мода — текущий рабочий каталог сессии.

### Справка по путям (если переменные не подтянулись в сессию):
- **Десктоп (`decop`)**:
  - `WOTR_PATH`: `C:\Program Files (x86)\Steam\steamapps\common\Pathfinder Second Adventure`
  - `WOTR_DECOMPILED`: `C:\Users\decop\Documents\WOTR mods\src`
  - `WOTR_BLUEPRINTS`: `C:\Users\decop\Documents\WOTR mods\Blueprints`
- **Ноутбук (`Иуда`)**:
  - `WOTR_PATH`: `C:\Program Files (x86)\Steam\steamapps\common\Pathfinder Second Adventure`
  - `WOTR_DECOMPILED`: `C:\Users\Иуда\Documents\wxrk\src`
  - `WOTR_BLUEPRINTS`: `C:\Users\Иуда\Documents\wxrk\blueprints`

Если переменная читается пустой в сессии PowerShell:
```powershell
foreach ($n in 'WOTR_PATH','WOTR_DECOMPILED','WOTR_BLUEPRINTS') {
    if (-not (Get-Item "env:$n" -ErrorAction SilentlyContinue).Value) {
        $v = [Environment]::GetEnvironmentVariable($n, 'User')
        if (-not $v) { $v = [Environment]::GetEnvironmentVariable($n, 'Machine') }
        if ($v) { Set-Item "env:$n" $v }
    }
}
```

---

## 2. Сборка и установка

Сборка осуществляется через `dotnet` CLI (`net48`, используется targeting pack `Microsoft.NETFramework.ReferenceAssemblies`):

```powershell
dotnet build ForgottenItems.sln -c Debug
```

`.csproj` автоматически:
- Находит зависимости игры в `$(WOTR_PATH)\Wrath_Data\Managed\...`.
- При сборке копирует `ForgottenItems.dll` и `Info.json` в `$(WOTR_PATH)\Mods\ForgottenItems` (цель `DeployToGame`).
- Все `Reference` идут с `<Private>false</Private>`. При возникновении ошибки `CS0012` нужно добавить недостающую сборку из `Wrath_Data\Managed` в `.csproj`.

---

## 3. Устройство проекта

```
WOTR_ForgottenItems/
├── ForgottenItems/             # C# мод для игры (Unity Mod Manager)
│   ├── Main.cs                 # Точка входа UMM, отрисовка OnGUI, Tick сканера
│   ├── ItemRestorer.cs         # Harmony-патч и модуль возвращения предметов торговцам
│   ├── Scanner.cs              # Скан блюпринтов (по кадрам, FrameBudgetMs = 30)
│   ├── ReferenceWalker.cs      # Рефлексивный обход полей компонентов и блюпринтов
│   ├── ItemRecord.cs           # Классификатор ссылок и формирование вердиктов
│   ├── SceneScanner.cs         # Парсер сцен (UnityFS + LZ4) для проверки размещения сундуков/NPC
│   ├── Names.cs                # Фильтры типовых предметов и локализация
│   └── ReportWriter.cs         # Генерация CSV-отчета (UTF-8 with BOM, ';')
├── tools/                      # Офлайн-утилиты
│   ├── build_items_list.py     # Скрипт полного анализа дампа блюпринтов без запуска игры
│   └── known_items.txt         # Эталонный список забытых предметов (из SparsSorcerousSundries)
├── ITEMS.md                    # Рабочий каталог кандидатов со статусами ручной проверки
├── CLAUDE.md                   # Исторический файл инструкций
└── AGENTS.md                   # Данная инструкция для всех AI
```

### Важные правила синхронизации:
**Мод на C# и скрипт `tools/build_items_list.py` реализуют абсолютно идентичные правила.**
Если меняется логика вердиктов или держателей ссылок — правки вносятся параллельно в C# (`ItemRecord.cs`, `Scanner.cs`) и Python (`tools/build_items_list.py`).

---

## 4. Разведка офлайн (без запуска игры)

1. **Декомпилированный код (`$env:WOTR_DECOMPILED`)**:
   Плоская структура: каталог назван по полному namespace (напр. `Kingmaker.Blueprints.Items.Equipment`), внутри файлы классов.
2. **Дамп блюпринтов (`$env:WOTR_BLUEPRINTS`)**:
   236k файлов `.jbp` (JSON). GUID — 32 hex символа. Ссылки вида `"!bp_<guid>"`.
   Поиск по всему дампу делайте локализованно (по папкам `Equipment`, `Weapons`, `Loot` и т.д.) или скриптами с кэшированием, не запуская рекурсивный `grep` по всем 236k файлам сразу.
3. **Сцены (`$env:WOTR_PATH\Bundles\*.scenes`)**:
   UnityFS LZ4. Ссылки на блюпринты хранятся в открытом виде как 32 hex символа в `_mechanics` и сценах состояний.

---

## 5. Работа со списком `ITEMS.md`

`ITEMS.md` перегенерируется скриптом:
```powershell
python tools/build_items_list.py --cache "$env:TEMP\forgotten_items_graph.pkl"
```
Скрипт сохраняет вручную проставленные колонки **«Статус»** и **«Заметка»** по GUID.
- `забыт` — подтверждено, что предмет в игре недоступен / забыт.
- `есть` — ложное срабатывание (найден способ получения в игре; в заметку пишется, где).
- `мусор` — технический/служебный/сломанный предмет, восстанавливать не нужно.
- `?` — кандидат требует проверки.

---

## 6. Соглашения

- Язык комментариев, документации и логов — русский.
- Никаких захардкоженных абсолютных путей к игре или каталогам пользователя.
- Временные скрипты и кэши складывать в `%TEMP%` или scratchpad.
