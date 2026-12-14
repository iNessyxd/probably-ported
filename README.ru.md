<img src="assets/icon.svg" width="64" height="64" alt="Probably Ported icon">

# Probably Ported

[English](README.md) | **Русский**

Сборщик нативного порта игры ***Probably Stolen*** (Questing Goose Studio / tinyBuild) для **macOS на Apple Silicon (`arm64`)**.

Превращает вашу **легально купленную** Windows-версию *Probably Stolen* в нативное приложение macOS (`.app`) на базе официального Apple Silicon плеера Unity `2021.3.45f2`, шейдеров Metal, нативного Cocoa-лончера и официального ARM64 Steamworks SDK от Valve — **без Wine, CrossOver и Rosetta 2**.

> **Важно — требуется легально купленная копия игры (Bring Your Own Game)**
> - В репозитории **нет игровых ассетов, бинарников или каких-либо защищённых авторским правом файлов игры**.
> - Проект **не содержит обходов DRM и эмуляторов Steam**.
> - **Steam-сборка строго проверяет владение игрой при каждом запуске** через официальную ARM64-библиотеку Valve `libsteam_api.dylib` (`SteamAPI.Init()` + `SteamApps.BIsSubscribedApp(4348910)`) и запущенный клиент Steam для macOS.
> - **При сборке автоматически отклоняются взломанные копии и Steam-эмуляторы** — принимаются только оригинальные купленные файлы (Steam или официальные DRM-free релизы на других площадках).
> - Исходная папка с игрой используется строго **только для чтения** и никогда не изменяется.

---

## Возможности

- **100% нативный Apple Silicon (`arm64`) и Metal**: работает напрямую на Mac с чипами M-серии без Wine, CrossOver и Rosetta (`Mach-O 64-bit arm64`).
- **Высокий FPS**: по результатам тестов **~114–120 FPS** (с ProMotion VSync ON) и **195–227 FPS** (с VSync OFF) в активном геймплее на Metal без фризов (см. [docs/VERIFICATION_REPORT.md](docs/VERIFICATION_REPORT.md)).
- **Полная поддержка настроек и сохранений**: работают все 5 категорий настроек (Геймплей, Звук, Экран включая Windowed / FullScreenWindow / ExclusiveFullScreen и VSync, Диалоги, Управление), переключение локализаций и слоты сохранения/загрузки между перезапусками.
- **Нативная интеграция со Steamworks**: используется официальная ARM64-библиотека Valve `libsteam_api.dylib` (Steamworks SDK `1.63`), а в `com.rlabrecque.steamworks.net.dll` исправляется выравнивание структур с Windows (`Pack=8`) на ABI macOS (`Pack=4`).
- **Адаптация под macOS**: стандартное меню Cocoa (`Cmd+Q`, `Cmd+H`, `Cmd+M`, `Ctrl+Cmd+F`), корректная работа с Retina-экранами и вырезом (notch), а также загрузка модов из папки `Mods/` рядом с `.app`.

---

## Требования

- **Mac**: Apple Silicon (`arm64` — M1 / M2 / M3 / M4 / M5) под управлением **macOS 11.0+**
- **Легально купленная копия *Probably Stolen*** (Steam AppID `4348910` или официальный DRM-free релиз)
- **Steam для macOS** (нужен во время запуска для Steam-копий, чтобы подтвердить лицензию)
- **Xcode Command Line Tools**:
  ```bash
  xcode-select --install
  ```
- **.NET SDK 10.0+** (для конвертера ассетов и патчера сборок на `Mono.Cecil`):
  ```bash
  brew install --cask dotnet-sdk
  ```
  *(или установите с [dot.net](https://dotnet.microsoft.com/download))*
- **Python 3** (входит в состав Xcode Command Line Tools)
- **Место на диске**: ~4–5 ГБ временно при первой сборке для распаковки официального плеера Unity `2021.3.45f2` (временный `.pkg` удаляется автоматически после извлечения).

---

## Пошаговая инструкция

### 1. Получите файлы вашей купленной Windows-версии игры на Mac

Так как в Steam для *Probably Stolen* сейчас доступен только Windows-депот, перенесите файлы вашей купленной копии (папку `Probably Stolen`, содержащую `Probably Stolen_Data/`) на Mac любым из официальных способов:

#### Способ A — Через встроенную консоль Steam (без сторонних программ)
1. Запустите **Steam** на macOS и войдите в аккаунт, на котором куплена *Probably Stolen*.
2. Откройте консоль Steam командой в Терминале (или через Safari):
   ```bash
   open "steam://open/console"
   ```
3. В консоли Steam скачайте Windows-депот игры (AppID `4348910`):
   ```text
   download_depot 4348910 <windows_depot_id>
   ```
   *(Актуальный ID Windows-депота можно посмотреть на SteamDB для AppID `4348910`.)*
4. После загрузки Steam выведет путь к скачанной папке (обычно внутри `~/Library/Application Support/Steam/Steam.AppBundle/Steam/Contents/MacOS/steamapps/content/app_4348910/`).

#### Способ B — Через SteamCMD
```bash
brew install --cask steamcmd
steamcmd \
  +@sSteamCmdForcePlatformType windows \
  +force_install_dir "$HOME/Games/Probably Stolen" \
  +login <ваш_логин_steam> \
  +app_update 4348910 validate \
  +quit
```

#### Способ C — Скопировать с Windows-ПК или из официального DRM-free дистрибутива
Скопируйте папку `Probably Stolen` (внутри которой находится `Probably Stolen_Data/`) на свой Mac.

---

### 2. Клонируйте репозиторий и соберите нативное приложение

```bash
git clone https://github.com/iNessyxd/probably-ported.git
cd probably-ported
./scripts/build_port.sh "/путь/к/Probably Stolen"
```

Пути также можно задать через переменные окружения:
```bash
SOURCE_DIR="/путь/к/Probably Stolen" OUT_APP="$HOME/Applications/Probably Stolen.app" ./scripts/build_port.sh
```

> Если `SOURCE_DIR` не передан, `build_port.sh` автоматически проверит стандартный путь `~/Library/Application Support/Steam/steamapps/common/Probably Stolen`.

При первой сборке автоматически скачиваются:
1. Официальный Apple Silicon плеер Unity `2021.3.45f2` с `download.unity3d.com` (кэшируется в `.cache/unity-2021.3.45f2/player`).
2. Официальная библиотека Valve `libsteam_api.dylib` (`arm64`) из `Steamworks.NET 2025.163.0` (Steamworks SDK `1.63`) с проверкой SHA-256 (кэшируется в `.cache/steamworks-2025.163.0/`).
3. Официальный транслятор шейдеров `Unity-Technologies/HLSLcc` и база типов `UABEA` `classdata.tpk`.

Повторные сборки используют `.cache/` и выполняются за несколько секунд.

---

### 3. Запустите игру

1. **Для Steam-версии**: убедитесь, что **Steam для macOS** запущен и выполнен вход в аккаунт, на котором куплена *Probably Stolen* (`AppID 4348910`).
2. Запустите собранный бандл:
   ```bash
   open "dist/Probably Stolen.app"
   ```
   *(Или перенесите `dist/Probably Stolen.app` в `/Applications` и запускайте как обычное приложение macOS.)*

---

## Сохранения, логи и моды

| Данные | Путь на macOS |
|---|---|
| **Сохранения и настройки (`SaveFile.es3`, `save_*.es3`)** | `~/Library/Application Support/com.questinggoosestudio.probablystolen/` |
| **Логи игры (`Player.log`)** | `~/Library/Logs/Questing Goose Studio/Probably Stolen/Player.log` |
| **Папка модов** | `Mods/` рядом с `Probably Stolen.app` (например `dist/Mods/` или `/Applications/Mods/`) |

---

## Как это устроено

| Компонент | Назначение |
|---|---|
| `tools/extract_unity_player.sh` | Скачивает и извлекает официальный `arm64` Unity `2021.3.45f2` Standalone Player (`UnityPlayer.dylib`, Mono, macOS BCL, `unity default resources`). |
| `tools/extract_steamworks.sh` | Скачивает и проверяет по SHA-256 официальную библиотеку Valve `libsteam_api.dylib` (`arm64`) из `rlabrecque/Steamworks.NET` `2025.163.0` (Steamworks SDK `1.63`). |
| `tools/shader_transpiler/` и `tools/asset_converter/` | Собирает `Unity-Technologies/HLSLcc` под `arm64`, переводит все DXBC-шейдеры в Metal, переводит `TargetPlatform` на `StandaloneOSX` (`2`) и `m_GraphicsAPIs` на Metal (`16`), а также мигрирует Addressables-бандлы на `StandaloneOSX`. |
| `src/managed_patcher/` | С помощью `Mono.Cecil`: заменяет Win32 `user32.dll` P/Invoke в `ModWindowControl` на API Unity `Display`/`Screen`; исправляет выравнивание структур в `com.rlabrecque.steamworks.net.dll` с Windows (`Pack=8`) на macOS (`Pack=4`); включает строгую проверку лицензии в `SteamManager.Awake()`; защищает инициализацию Harmony в `ModSteamGuard`; адаптирует `EmporiumOption` под Retina-экраны и `ModLoader.ModsPath` под `.app`. |
| `src/native/mac_launcher.m` | Нативный Cocoa-лончер: регистрирует `PlayerApplication`/`PlayerAppDelegate`, стандартное меню macOS и предварительную проверку запущенного клиента Steam с нативным диалогом `NSAlert`. |
| `scripts/build_port.sh` | Полный пайплайн сборки: проверяет подлинность исходных файлов (отклоняя эмуляторы Steam и взломанные копии), конвертирует ассеты, патчит сборки, удаляет Windows-бинарники и выполняет ad-hoc подпись `codesign --verify --strict`. |

---

## Проверка и тестирование

При запущенном Steam (с аккаунтом, владеющим *Probably Stolen*, для живых тестов) можно запустить полный набор проверок:

```bash
SOURCE_DIR="/путь/к/Probably Stolen" ./tests/run_all_tests.sh
```

Отдельные тесты:
- `./tests/test_source_integrity.sh "/путь/к/Probably Stolen"` — проверяет подлинность исходной папки и (при указании `BASELINE_MANIFEST=...`) точную неизменность по SHA-256.
- `./tests/test_binary_native.sh` — проверяет строго `arm64` Mach-O, чистые зависимости `otool -L`, экспорты официальной `libsteam_api.dylib`, отсутствие Windows PE-файлов и строгую проверку `codesign`.
- `./tests/test_assets_and_shaders.sh` — проверяет платформу `StandaloneOSX`, графический API Metal, скомпилированные Metal-шейдеры и Addressables-бандлы.
- `python3 ./tests/test_settings_and_saves.py` — автоматическая проверка всех 5 категорий настроек и цикла сохранения/загрузки через перезапуск (с автоматическим резервным копированием ваших реальных сохранений).
- `python3 ./tests/test_live_gameplay_and_fps.py` — проверка нативного запуска, ввода Cocoa/`CGEvent`, локализации, замера FPS в `InventoryScene` и аудита `Player.log`.

---

## Решение проблем

- **Окно «Steam Must Be Running» или «Steam License Required» при запуске**:
  Запустите **Steam для macOS** и убедитесь, что вы вошли в аккаунт, на котором куплена *Probably Stolen* (AppID `4348910`). Автономный режим Steam (Offline Mode) также работает после первичного входа и кэширования лицензии.
- **Сборка отклоняет папку (`Detected non-official Steam emulator / crack artifacts` или несовпадение размера `steam_api64.dll`)**:
  Поддерживаются только оригинальные немодифицированные копии игры. В Steam выполните **Свойства → Установленные файлы → Проверить целостность файлов игры** (или перекачайте через `+app_update 4348910 validate`) и повторите сборку.
- **Предупреждение Gatekeeper при открытии `Probably Stolen.app`**:
  Приложение подписывается локальной ad-hoc подписью на вашем Mac. Если Finder блокирует запуск, нажмите правой кнопкой → **Открыть**, либо выполните:
  ```bash
  xattr -dr com.apple.quarantine "dist/Probably Stolen.app"
  ```
- **Ошибка версии `dotnet`**:
  Убедитесь, что установлен `.NET SDK 10.0` или новее (`dotnet --list-sdks`).

---

## Отказ от ответственности и лицензия

Инструментарий переноса, скрипты и патчи в этом репозитории распространяются под лицензией [MIT](LICENSE).

*Probably Stolen* разработана **Questing Goose Studio** и издана **tinyBuild**. Unity является товарным знаком **Unity Technologies**. Steam и Steamworks являются товарными знаками **Valve Corporation**. Это независимый неофициальный инструмент сообщества, не связанный с Questing Goose Studio, tinyBuild, Unity Technologies или Valve.
