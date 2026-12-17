param(
    [string]$Assets = "$env:LOCALAPPDATA\RavenHud\assets",
    [string]$Venv = "$env:LOCALAPPDATA\RavenHud\venv"
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$recDir = Join-Path $root 'recognition'
$reqFile = Join-Path $recDir 'requirements.txt'
$prepScript = Join-Path $recDir 'prepare-catalog.ps1'

if (-not (Test-Path $reqFile)) {
    throw "Не найден файл $reqFile. Запускай setup.ps1 из папки RavenHUD."
}

$python = Get-Command python -ErrorAction SilentlyContinue
if (-not $python) {
    throw "Не найден Python в PATH. Установи Python 3.10+ (x64) с python.org и поставь галочку 'Add Python to PATH'."
}

Write-Host "[1/2] Подготовка локального Python-окружения в $Venv..." -ForegroundColor Cyan
if (-not (Test-Path (Join-Path $Venv 'Scripts\python.exe'))) {
    & python -m venv $Venv
    if ($LASTEXITCODE -ne 0) { throw "Не удалось создать venv." }
}

$venvPy = Join-Path $Venv 'Scripts\python.exe'
& $venvPy -m pip install --upgrade pip --quiet
& $venvPy -m pip install -r $reqFile --quiet
if ($LASTEXITCODE -ne 0) { throw "Не удалось установить зависимости из requirements.txt." }

Write-Host "[2/2] Загрузка и проверка SHA-256 каталога (179 значков) в $Assets..." -ForegroundColor Cyan
New-Item -ItemType Directory -Force -Path $Assets | Out-Null
& $prepScript -Assets $Assets
if ($LASTEXITCODE -ne 0) { throw "Не удалось подготовить каталог эталонов." }

$layoutFile = Join-Path $Assets 'match-details.png'
Write-Host ""
Write-Host "Готово!" -ForegroundColor Green
if (-not (Test-Path $layoutFile)) {
    Write-Host "Последний шаг перед первым запуском распознавания:" -ForegroundColor Yellow
    Write-Host "  1. Сделай один чистый скриншот вкладки Match Details -> Players (2560x1440, английский интерфейс)."
    Write-Host "  2. Сохрани его как: $layoutFile"
    Write-Host "  3. (Опционально) Сохрани один скриншот лобби как $(Join-Path $Assets 'lobby.png') для автоочистки на лобби и итогах."
}
Write-Host "Затем запусти RavenHud.exe." -ForegroundColor Cyan
