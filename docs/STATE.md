# Состояние RavenHUD

## Актуальное состояние

- **Релиз и стек**: готова сборка **v1.7.0** (Чаты 1–4 поверх незакоммиченной базы `v1.6.0` в рабочем дереве, готово к финальному ревью и релизу на GitHub). Windows 10 (19041+) / Windows 11 x64, WPF, `.NET 10`.
- **Единый источник версии**: `<Version>1.7.0</Version>` в [RavenHud.csproj](../RavenHud.csproj) → `UpdateService.CurrentVersionTag` (`v1.7.0`); в [installer/RavenHUD.iss](../installer/RavenHUD.iss) — `MyAppVersion = "1.7.0"`.
- **Основные команды** (при необходимости используйте `%LOCALAPPDATA%\Microsoft\dotnet-10\dotnet.exe`):
  - Сборка: `dotnet build -c Release`
  - Автотесты: `dotnet test tests/RavenHud.Tests -c Release`
  - Автономный стенд: `dotnet run -c Release`
  - Релизные артефакты `dist/`: `.\scripts\build-release.ps1`
- **Ключевые возможности и модули `v1.7.0`**:
  - **Распознавание и геометрия**: [NativeRecognizer.cs](../src/NativeRecognizer.cs) (`ComputeActive16By9Viewport`, `CropBgra`, `IsConfidentlyEmptySlot`) — 182 перка, консервативные пустые слоты, поддержка **`16:9`**, **`16:10`** (`1920×1200`, `2560×1600`) и **`21:9` Ultrawide** (`2560×1080`, `3440×1440`) без лишних LOH-аллокаций на геймплее.
  - **Шпаргалка Убийцы и тактические бейджи**: [KillerCatalog.cs](../src/KillerCatalog.cs), `recognition/killers-catalog.json` (45 убийц до патча `10.3.2` + легендарные образы), [PlayerOcrService.cs](../src/PlayerOcrService.cs) (`ReadKillerNameFromBgraAsync`), [PerkCategories.cs](../src/PerkCategories.cs) (10 микро-бейджей `ОСВ`/`НЕС`/`ОСК`/`ЛЮД`/`БРМ`/`УЗЫ`/`ДОК`/`УСП`/`ОБО`/`ПОВ`).
  - **Мини-карта и интро-OCR**: [MapCatalog.cs](../src/MapCatalog.cs), `recognition/maps-catalog.json` (47 карт с `anchor12Ru`), [MapOcrService.cs](../src/MapOcrService.cs) (EN + RU, интро-ROI `x: 2%..56%`, проекция полосы `Match Details` на активную `16:9`-зону), [MapOverlayWindow.cs](../src/MapOverlayWindow.cs) (2 этажа `Midwich` `1Э`/`2Э`, усиленная ось `▲12`/`6`, авто-фокус `СТАРТ` 12 с), [LiveCaptureCoordinator.cs](../src/LiveCaptureCoordinator.cs) (`IntroMapScanState`).
  - **Web Companion и UX**: [WebCompanionServer.cs](../src/WebCompanionServer.cs) (read-only HTTP + SSE на `TcpListener`, порты `27410..27420`, выкл. по умолчанию), [QrCodeGenerator.cs](../src/QrCodeGenerator.cs), [OverlayPositioner.cs](../src/OverlayPositioner.cs) (относительные координаты `(relX, relY)` с переносом `1080p ↔ 1440p ↔ 4K`), 3 пресета HUD (**Компактный**, **Баланс**, **Читаемый**), Zero-Setup захват эталона `Match Details` прямо из окна игры.
  - **Отзывчивость фокуса**: [WindowEventMonitor.cs](../src/WindowEventMonitor.cs) на Win32 `SetWinEventHook` (`EVENT_SYSTEM_FOREGROUND`, `EVENT_SYSTEM_MINIMIZESTART`/`END`, `EVENT_OBJECT_LOCATIONCHANGE` по PID игры, закреплённый делегат, coalesce, `UnhookWinEvent` в `Dispose()`); `liveTimer` в [PreviewWindow.xaml.cs](../src/PreviewWindow.xaml.cs) замедлен с `220 мс` до **`1000 мс`** (не вызывает `Refresh()` без событий/таймаутов).
- **Итоговые проверки `v1.7.0` (`%LOCALAPPDATA%\Microsoft\dotnet-10\dotnet.exe`)**:
  - `dotnet build -c Release`: **0 ошибок, 0 предупреждений**.
  - `dotnet test tests\RavenHud.Tests -c Release`: **92/92 зелёных** (`0` провалено, `0` пропущено, `167 ms`; включает `NativeRecognizerViewportTests` и `WindowEventMonitorTests`).
  - `--bench-native`:
    - `holdout-v2`: `pos=16 neg=22 fp=0 fn=0 rows=64/64 acc=237/237 (100.00%) cov=237/256 (92.58%) alias=9/10 avgMs=99.1`.
    - `holdout-yt-1440p`: `pos=14 neg=20 fp=0 fn=0 rows=56/56 acc=204/204 (100.00%) cov=204/224 (91.07%) alias=18/18 avgMs=91.7`.
    - Синтетика `16:10` / `21:9` (`m01-players.png` / `m01-hud.png` → `3440×1440`, `2560×1600`, `2560×1080`, `1920×1200`): `pos=4 neg=2 fp=0 fn=0 rows=16/16 acc=56/56 (100.00%) cov=56/64 (87.50%) alias=8/8` (`64/64` слотов, `0` FP).
  - `--killer-ocr-test`: `holdout-yt-1440p` + `holdout-v2` + `match-details.png` **31/31 (100.00%)** (Чат 2); синтетика `16:10` / `21:9` **4/4** (`deathslinger`, `empty=0 unknown=0`).
  - `--map-ocr-test`: побайтово идентичный результат `treatment-theatre` (`Лечебный зал`) на `m01-players.png`, `m01-3440x1440.png` и `m01-2560x1600.png`.
  - `--wgc-self-test`: пройден (`hotkey_conflict_detected=True`, `settings_saved_scale=95`, `match1` `14/16`, `hud_kept` `14/16`, `match2` `15/16`, `loading_reset`, `match3` `14/16`, `scoreboard_reset`, `after_close state=Waiting rows=0`).
  - Визуальная проверка реальных WPF-окон на светлом и тёмном фоне: подтверждена в Чатах 1–3 (`Coal Tower`, `Midwich` `1Э`/`2Э`, `IntroBoost`, плашка Убийцы, бейджи перков, 3 пресета HUD, вкладки «Захват» с QR-кодом и «Эталоны»).
- **Релизные артефакты `dist/` (`.\scripts\build-release.ps1`, Inno Setup `6.7.3`)**:
  - `dist\RavenHUD-win-x64.zip` (`67.5 МБ`, `70 778 685` Б, 8 файлов включая `recognition\killers-catalog.json` и `README.md` `v1.7.0`): `960f960d42277e552b155ab59d0c5114f4e05494512bf7821045b19d6f8f5638`
  - `dist\RavenHUD-Setup-1.7.0.exe` (`51.3 МБ`, `53 842 720` Б): `c35d7cb00678e773421bb380c70796496aea046aada9e1c803e2f417e0f83eeb`
  - Суммы проверены по `dist\RavenHUD-win-x64.zip.sha256`, `dist\RavenHUD-Setup-1.7.0.exe.sha256` и `dist\SHA256SUMS.txt` (UTF-8 без BOM).
  - `FileVersionInfo`: `RavenHud.exe` `FileVersion=1.7.0.0`, `ProductVersion=1.7.0+4db1b45da1c7e31da308b91b3a71daa71f2ba10c`; `RavenHUD-Setup-1.7.0.exe` `ProductVersion=1.7.0`.
- **Открытые вопросы**:
  - Живой прогон поверх запущенного клиента DBD (включая ширину интро-баннера для самых длинных карт вроде `RACCOON CITY POLICE STATION EAST WING`, реальные мониторы `16:10` / `21:9` и телефон в LAN через QR-код).
  - Эксклюзивный полноэкранный режим (**Exclusive Fullscreen** для WPF-оверлея; альтернатива — встроенный Web Companion), совместимость с EAC и юридическая применимость правил BHVR.
- **Ссылки**:
  - Визуальные эталоны (проверять на светлом и тёмном фоне): [карточки](visual-reference.jpg) и [колонка](visual-reference-column.jpg).
  - Методика распознавания: [RECOGNITION.md](RECOGNITION.md) и [README.md](../README.md).
  - Подробный технический журнал, все замеры и история этапов (`01–05`, включая `v1.6.0` и `v1.7.0` Чаты 1–4): [HISTORY.md](HISTORY.md).
