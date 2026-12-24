# Состояние RavenHUD

## Актуальное состояние

- **Релиз и стек**: опубликован релиз **v1.7.0** (коммит кода `f182496`, Windows 10 19041+ / Windows 11 x64, WPF, `.NET 10`).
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
- **Релизные артефакты `dist/` (`.\scripts\build-release.ps1`, Inno Setup `6.7.3`, коммит `f182496`)**:
  - `dist\RavenHUD-win-x64.zip` (`67.5 МБ`, 8 файлов включая `recognition\killers-catalog.json` и `README.md` `v1.7.0`): `4c8a227448e2f9879037952ee8ad6d4f240b3a0a4329214c53959aa0af211747`
  - `dist\RavenHUD-Setup-1.7.0.exe` (`51.4 МБ`): `523ca10b784921546a33b703b3c67203cf80bcb36021b328961a6d6a9e303bb2`
  - Суммы проверены по `dist\RavenHUD-win-x64.zip.sha256`, `dist\RavenHUD-Setup-1.7.0.exe.sha256` и `dist\SHA256SUMS.txt` (UTF-8 без BOM).
  - `FileVersionInfo`: `RavenHud.exe` `FileVersion=1.7.0.0`, `ProductVersion=1.7.0+f182496376fb9359c9971ac9b2c3d37e9a92ca77`; `RavenHUD-Setup-1.7.0.exe` `ProductVersion=1.7.0`.
- **Открытые вопросы**:
  - Живой прогон поверх запущенного клиента DBD (включая ширину интро-баннера для самых длинных карт вроде `RACCOON CITY POLICE STATION EAST WING`, реальные мониторы `16:10` / `21:9` и телефон в LAN через QR-код).
  - Эксклюзивный полноэкранный режим (**Exclusive Fullscreen** для WPF-оверлея; альтернатива — встроенный Web Companion), совместимость с EAC и юридическая применимость правил BHVR.
- **Ссылки**:
  - Визуальные эталоны (проверять на светлом и тёмном фоне): [карточки](visual-reference.jpg) и [колонка](visual-reference-column.jpg).
  - Методика распознавания: [RECOGNITION.md](RECOGNITION.md) и [README.md](../README.md).
  - Подробный технический журнал, все замеры и история этапов (`01–05`, включая `v1.6.0` и `v1.7.0` Чаты 1–4): [HISTORY.md](HISTORY.md).
