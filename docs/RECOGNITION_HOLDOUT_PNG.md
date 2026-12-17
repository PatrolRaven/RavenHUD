# RavenHUD — первый контрольный прогон на исходных PNG

Прогон выполнен на замороженном профиле `dbd-steam-en-1440p-2026-12-17` и каталоге 10.3.2a без изменений кода, эталонов и порогов.

## Входные исходные PNG

Все пять файлов взяты локально из `D:/Media/Photo` вне калибровочного матча (`starter-match`).

| Файл в прогоне | Исходный файл | Размер PNG | Экран | Результат |
| --- | --- | --- | --- | --- |
| `m01-players.png` | `Screenshot 2026-12-17 161352.png` | 2543 × 1382 | Players (Ormond, Custom game, The Blight) | `matchDetails: true`, 4 строки, 16 слотов |
| `m01-hud.png` | `Screenshot 2026-12-17 161451.png` | 2548 × 1439 | Обычный HUD того же матча | `matchDetails: false` |
| `m01-killer-power.png` | `Screenshot 2026-12-17 161605.png` | 2542 × 1385 | Killer Power | `matchDetails: true`, 0 строк |
| `m01-quests.png` | `Screenshot 2026-12-17 161612.png` | 2550 × 1388 | Quests | `matchDetails: true`, 0 строк |
| `s01-lobby.png` | `Dead by Daylight/Dead by Daylight Screenshot 2026.12.17 - 15.31.16.56.png` | 2560 × 1440 | Лобби выживших | `matchDetails: false` |

## Разметка и результат по `m01-players.png`

Видео с наведением для этого матча не записывалось. Разметка выполнена визуальной сверкой каждого из 16 слотов с эталонами каталога 10.3.2a; все 4 перка строки 1 дополнительно видны в правом нижнем HUD на `m01-hud.png`. Общий значок Halloween во второй строке (слот 3) без подсказки размечен как пара кандидатов `["Will to Live", "Decisive Strike"]`.

| Строка | 1 | 2 | 3 | 4 |
| --- | --- | --- | --- | --- |
| 2B | Lithe | Champion of Light | Blast Mine | Resilience |
| Ace Visconti | Iron Will | Dead Hard | Will to Live / Decisive Strike | Background Player |
| A2 | Resilience | Dead Hard | Five Moves Ahead | Finesse |
| Thalita Lyra | Five Moves Ahead | Wide Open Throttle | Do No Harm | Dead Hard |

- Точность среди выданных имён: **15/15 (100%)**, включая три перка, ранее не встречавшихся в калибровке и видеопилоте (`Iron Will`, `Background Player`, `Wide Open Throttle`).
- Покрытие известных перков именами: **15/16 (93,75%)**; 16-й слот корректно определён как общий значок `["Will to Live", "Decisive Strike"]` (`correctAliasFamilies: 1/1`).
- Ошибки детекции экрана и строк: `falsePositives: 0/2`, `falseNegatives: 0/3`, `missedRows: 0/4`, `extraRows: 0`, `unsupportedNegatives: 0`.
- Ограничения: матч является пользовательской игрой (на `Quests` отображается `Unable to complete quests in Custom games`), пустых слотов выживших нет, `Players` снят в оконном размере `2543 × 1382`, а не в полном `2560 × 1440`.

## Дополнительная проверка `2560 × 1440` (DVR 2v8)

На локальной записи `C:/Users/georg/Videos/NVIDIA/Dead by Daylight/Dead by Daylight 2026.08.15 - 14.43.23.07.DVR.mp4` (`2560 × 1440`, 60 fps, 300 с, режим 2v8) выполнен скан 600 кадров с шагом 0,5 с:
- Экран загрузки (00:05) и обычный HUD (04:55), а также все 596 кадров вне меню дали `matchDetails: false` (0 ложных обнаружений).
- На открытом экране `Match Details → Players` 2v8 (00:28.5) и `Killer Power` 2v8 (00:51.5) заголовки обнаружены (`matchDetails: true`), но ложных строк 1v4 не выдано (`rows: []`).

## Воспроизведение

```powershell
$dir = New-Item -ItemType Directory -Force "$env:TEMP/RavenHud-holdout-png"
$photo = 'D:/Media/Photo'
Copy-Item -LiteralPath "$photo/Screenshot 2026-12-17 161352.png" -Destination "$dir/m01-players.png" -Force
Copy-Item -LiteralPath "$photo/Screenshot 2026-12-17 161451.png" -Destination "$dir/m01-hud.png" -Force
Copy-Item -LiteralPath "$photo/Screenshot 2026-12-17 161605.png" -Destination "$dir/m01-killer-power.png" -Force
Copy-Item -LiteralPath "$photo/Screenshot 2026-12-17 161612.png" -Destination "$dir/m01-quests.png" -Force
Copy-Item -LiteralPath "$photo/Dead by Daylight/Dead by Daylight Screenshot 2026.12.17 - 15.31.16.56.png" -Destination "$dir/s01-lobby.png" -Force

$py = "$env:TEMP/RavenHud-recognition-venv/Scripts/python.exe"
& $py recognition/recognize.py $dir.FullName --assets "$env:TEMP/RavenHud-start" --labels recognition/holdout-png-labels.json
```

[Разметка holdout PNG](../recognition/holdout-png-labels.json) · [Результат по пяти PNG](recognition-holdout-png-result.json)
