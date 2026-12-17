# RavenHUD — контрольный прогон на открытых видео `2560 × 1440` (YouTube, окт–дек 2026)

Независимая проверка замороженного профиля `dbd-steam-en-1440p-2026-12-17` и каталога 10.3.2a (без изменения кода, эталонов и порогов) на 14 уникальных публичных матчах 1v4 за выжившего и 20 отрицательных кадрах из открытых видео `2560 × 1440` на YouTube (каналы Ayrun, Not Hens, JRM, Naymeti, UKPLAYZ; октябрь–декабрь 2026 года).

Все видеофрагменты и извлечённые кадры обрабатываются только локально в `%TEMP%` и не хранятся в репозитории.

## Состав выборки (`34` кадра `2560 × 1440`)

### 14 положительных матчей (`224` видимых размеченных слота, все 4 выживших живы)

| Код | Источник YouTube | Таймкод | Канал | Карта и убийца |
| --- | --- | --- | --- | --- |
| `m01` | `https://www.youtube.com/watch?v=0WV8xCQo6AY` | `07:01` (`421s`) | Ayrun | Léry's Memorial Institute — The Deathslinger |
| `m02` | `https://www.youtube.com/watch?v=0WV8xCQo6AY` | `11:52` (`712s`) | Ayrun | Coldwind Farm (Thompson House) — The Wraith |
| `m03` | `https://www.youtube.com/watch?v=7ambxCYxfPY` | `07:15` (`435s`) | Ayrun | Hartshorne Mall (HallUpstairs) — The Terrifier |
| `m04` | `https://www.youtube.com/watch?v=7ambxCYxfPY` | `20:37` (`1237s`) | Ayrun | Hartshorne Mall (UnderRenovationStore) — The Terrifier |
| `m05` | `https://www.youtube.com/watch?v=hPktIBjwJjA` | `02:12` (`132s`) | Not Hens | MacMillan (Groaning Storehouse) — The Blight |
| `m06` | `https://www.youtube.com/watch?v=hPktIBjwJjA` | `09:52` (`592s`) | Not Hens | MacMillan (Coal Tower) — скрыт |
| `m07` | `https://www.youtube.com/watch?v=k-2n-WnlNFs` | `10:43` (`643s`) | Ayrun | Gideon Meat Plant (The Game) — скрыт |
| `m08` | `https://www.youtube.com/watch?v=wMlbkW9Kk8M` | `04:43` (`283s`) | Ayrun | The Decimated Borgo (Shattered Square) — Mephisto |
| `m09` | `https://www.youtube.com/watch?v=wMlbkW9Kk8M` | `15:49` (`949s`) | Ayrun | Raccoon City Police Station West Wing — The Oni |
| `m10` | `https://www.youtube.com/watch?v=7ZOx72s1pII` | `02:42` (`162s`) | Not Hens | Red Forest (Mother's Dwelling) — The Cannibal |
| `m11` | `https://www.youtube.com/watch?v=7ZOx72s1pII` | `07:38` (`458s`) | Not Hens | Dvarka Deepwood (Nostromo Wreckage) — The Mastermind |
| `m12` | `https://www.youtube.com/watch?v=EV3eLGzGdA0` | `12:40` (`760s`) | JRM | Backwater Swamp (Grim Pantry) — скрыт |
| `m13` | `https://www.youtube.com/watch?v=LsCwzzMhZB0` | `03:32` (`212s`) | JRM | Silent Hill (Midwich Elementary School) — The Spirit |
| `m14` | `https://www.youtube.com/watch?v=x4P9j_UnK44` | `13:26` (`806s`) | Naymeti | Backwater Swamp (The Pale Rose) — The Mastermind |

### 20 отрицательных кадров (`2560 × 1440`)

- 14 кадров обычного игрового HUD из тех же 14 матчей (`m01-hud.png` .. `m14-hud.png`).
- 1 лобби выживших (`TW3nQfE-mzw`, `00:20` → `s01-lobby.png`).
- 1 главное меню (`GSBW5GhXh9s`, `00:25` → `s02-menu.png`).
- 1 экран Loadout с 19 иконками перков (`B2X5i5PESfE`, `00:25` → `s03-loadout.png`).
- 2 итоговых экрана (`F-zf4iPI9Rg` `22:19` → `s01-score.png`, `x4P9j_UnK44` `18:08` → `s02-score.png`).
- 1 экран загрузки (`lpU5q5Egalo`, `00:20` → `s01-loading.png`).

## Происхождение разметки

В открытых геймплейных роликах игроки открывают `Match Details` на 1–2 секунды без наведения на подсказки. Разметка всех 224 слотов выполнена визуальным аудитом каждого из 67 уникальных распознанных перков (худший по `score` экземпляр каждого перка сверен рядом с эталоном каталога 10.3.2a) и всех 27 слотов со статусом `unknown` или `score < 0,90`. Для 18 слотов с общими значками Halloween (`Will to Live / Decisive Strike` ×16, `Down to the Last / Sole Survivor` ×1, `Bound by Obsession / Object of Obsession` ×1) в разметке указаны пары кандидатов; для 13 слотов, возвращённых как `unknown`, проставлены их истинные названия (`Déjà Vu` ×11, `Kindred` ×1, `Boon: Steadfast` ×1).

## Результаты замороженного распознавателя (`--labels`)

- `positiveFrames`: **14/14** (`falseNegatives: 0`).
- `negativeFrames`: **20/20** (`falsePositives: 0`, `unsupportedNegatives: 0`).
- `expectedRows`: **56/56** (`missedRows: 0`, `extraRows: 0`).
- `namedAccuracy`: **193/193 (100,0%)** по 67 уникальным перкам каталога 10.3.2a (цель ≥ 99% выполнена).
- `correctAliasFamilies`: **17/18** (16× `Will to Live / Decisive Strike` и 1× `Down to the Last / Sole Survivor`; 1× `Bound by Obsession / Object of Obsession` вернул `unknown`).
- `knownPerkCoverage`: **193/224 (86,16%)** — ниже целевых 90% с учётом 18 общих значков Halloween.
  - Среди однозначно именуемых перков (без 18 общих значков): **193/206 (93,69%)**.
  - Суммарно верно классифицированных слотов (точные имена + верные пары общих значков): **210/224 (93,75%)**.

### Разбор всех 14 недоопределённых слотов (помимо 17 верных общих значков)

1. **13 «глазастых» перков** (`Déjà Vu` ×11, `Kindred` ×1, `Bound by Obsession / Object of Obsession` ×1): во всех 13 случаях **1-е место по сходству было верным** (`0,808–0,934`), но из-за визуального сходства между тремя иконками глаз отрыв `margin` составил `0,023–0,073` при пороге `0,10`.
2. **1 слот `Boon: Steadfast`** (`m13`, R4S1): `score = 0,867`, `margin = 0,360` — не хватило `0,003` до порога `0,87`.

## Выявленные граничные случаи (отдельные проверки `2560 × 1440`)

1. **Не-живые состояния выживших** (5 дополнительных матчей: `6UKa1O6nNkY` `24:05` — 2 сбежавших; `UolsF5ugxkw` `15:05` — 1 DC/BOT; `LsCwzzMhZB0` `14:26` — 1 погибший; `mB9ZAbVFYk4` `03:10` — 1 принесён в жертву; `F-zf4iPI9Rg` `10:50` — 2 принесены в жертву):
   - При смене иконки роли на «сбежал», «DC», «череп» или «жертвоприношение» текущая версия `recognize.py` пропускает эту строку (`7/20` строк пропущено), хотя все 4 строки всегда лежат на фиксированной сетке с шагом `152 px` и их координаты однозначно выводятся из остальных живых строк.
   - На найденных 13 живых строках выдано 44 имени, 4 пары общих значков и 4 `unknown`.
2. **Игра за убийцу** (`eg46vqShx5I`, `01:48`, `2560 × 1440`): на скрытых/пустых синих ромбах выживших выдано `0/16` ложных имён.
3. **Смена верстки в осенних патчах 10.x**: в записях июня–августа 2026 (`0VZ5njwLuQQ`, `8kd1dtaUoxk`, `zUPFzgisTV4`) маркер `survivorMarker` смещён примерно на `+28 px` по X (`x ≈ 1003` вместо `975–976`), поэтому профиль `10.3.2` применим начиная с осенних патчей 10.x (октябрь–декабрь 2026).

## Ограничения

- Кадры получены из сжатого YouTube-видео (`2560 × 1440`), а не из исходных локальных PNG без пережатия.
- Ни в одном из 19 матчей не встретились реальные пустые слоты выживших (<4 перков) — эталон пустого слота по-прежнему не проверен.

[Разметка holdout YouTube 1440p](../recognition/holdout-youtube-1440p-labels.json) · [Результат JSON](recognition-holdout-youtube-1440p-result.json)
