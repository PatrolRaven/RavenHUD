# RavenHUD — проверка по записи матча на Ormond

Исходник `20261217-1233-36.7052227.mp4`, H.264, 2542 × 1440, 30 кадров/с. Продолжительность 2 минуты 13 секунд. Матч отличается от калибровочного матча на Dead Dawg Saloon. Профиль, пороги, каталог и код распознавания в этом прогоне использованы в готовом виде.

| Время от начала | Кадр | Результат |
| --- | --- | --- |
| 00:05 | Players, видны все перки | Обнаружен, четыре строки и 16 слотов |
| 01:56 | Quests | Обнаружен, без строк выживших |
| 02:00 | Killer Power | Обнаружен, без строк выживших |
| 02:03 | Обычный HUD | Match Details отсутствует |

Названия всех 16 перков прочитаны из подсказок. В таблице слоты идут слева направо, строки сверху вниз. Время указано в секундах от начала записи.

| Строка | 1 | 2 | 3 | 4 |
| --- | --- | --- | --- | --- |
| 2B | Resilience (8,53) | Five Moves Ahead (12,00) | Lithe (15,73) | Champion of Light (19,20) |
| Rebecca Chambers | We're Gonna Live Forever (60,53) | Botany Knowledge (56,80) | Made for This (52,80) | Do No Harm (49,07) |
| Meg Thomas | Blast Mine (64,80) | Decisive Strike (69,33) | Lithe (73,33) | Wiretap (77,87) |
| A2 | Five Moves Ahead (106,67) | Resilience (102,40) | Dead Hard (97,60) | Finesse (93,60) |

Распознаватель правильно назвал 15 из 15 выданных имён, покрытие 15/16 (93,75%). Точное имя второго перка Meg в JSON осталось неопределённым, набор кандидатов содержит подтверждённое по видео название Decisive Strike. Champion of Light и Botany Knowledge распознаны с первого раза по каталогу. Оба отсутствовали в первом матче. We're Gonna Live Forever правильно распознан на зелёном значке. Ложных обнаружений 0/1, пропущенных положительных кадров 0/3.

## Воспроизведение

Из корня проекта после установки зависимостей и [подготовки эталонов](RECOGNITION.md). Укажи текущий путь к записи, если файл перемещён из временной папки.

```powershell
$video = "$env:LOCALAPPDATA/Packages/Microsoft.ScreenSketch_8wekyb3d8bbwe/TempState/Recordings/20261217-1233-36.7052227.mp4"
$frames = New-Item -ItemType Directory -Force "$env:TEMP/RavenHud-video-123336/pilot"
$times = [ordered]@{'players' = 5; 'quests' = 116; 'killer-power' = 120; 'hud' = 123}
foreach ($frame in $times.GetEnumerator()) {
    ffmpeg -hide_banner -loglevel error -y -ss $frame.Value -i $video -an -frames:v 1 "$frames/m01-$($frame.Key).png"
    if ($LASTEXITCODE -ne 0) { throw "Could not extract $($frame.Key)" }
}
$py = "$env:TEMP/RavenHud-recognition-venv/Scripts/python.exe"
& $py recognition/recognize.py $frames.FullName --assets "$env:TEMP/RavenHud-start" --labels recognition/video-pilot-labels.json
```

[Разметка по подсказкам](../recognition/video-pilot-labels.json) · [Результат по четырём кадрам](recognition-video-pilot-result.json)
