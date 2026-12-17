param(
    [string]$OutDir = "dist\RavenHUD-win-x64",
    [string]$ZipPath = "dist\RavenHUD-win-x64.zip"
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    $dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
    $dotnet10 = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet-10\dotnet.exe'
    $dotnetExe = if (Test-Path $dotnet10) { $dotnet10 } elseif ($dotnet) { $dotnet.Source } else { throw "Не найден .NET 10 SDK." }

    [xml]$csproj = Get-Content (Join-Path $root 'RavenHud.csproj')
    $version = $csproj.Project.PropertyGroup.Version
    if (-not $version) { $version = '1.0.0' }

    $targetDir = Join-Path $root $OutDir
    $zipFile = Join-Path $root $ZipPath
    if (Test-Path $targetDir) { Remove-Item $targetDir -Recurse -Force }
    if (Test-Path $zipFile) { Remove-Item $zipFile -Force }

    Write-Host "Сборка компактного single-file релиза RavenHUD v$version (win-x64)..." -ForegroundColor Cyan
    & $dotnetExe publish -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -o $targetDir
    if ($LASTEXITCODE -ne 0) { throw "Ошибка dotnet publish." }

    Copy-Item -LiteralPath (Join-Path $root 'README.md') -Destination $targetDir -Force
    Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination $targetDir -Force

    Get-ChildItem -Path $targetDir -Include *.pdb,*.xml -Recurse -File | Remove-Item -Force -ErrorAction SilentlyContinue

    Compress-Archive -Path (Join-Path $targetDir '*') -DestinationPath $zipFile -Force

    $files = Get-ChildItem -Path $targetDir -Recurse -File
    $zipSize = [math]::Round((Get-Item $zipFile).Length / 1MB, 1)
    Write-Host "Портативный релиз готов: $targetDir ($($files.Count) файлов)" -ForegroundColor Green
    Write-Host "Архив для автообновления/portable: $zipFile ($zipSize МБ)" -ForegroundColor Green
    $files | Select-Object @{N='RelativePath';E={$_.FullName.Substring($targetDir.Length + 1)}}, Length | Format-Table -AutoSize

    # Сборка классического Windows-установщика через Inno Setup (если установлен)
    $isccCandidates = @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
        'C:\Program Files\Inno Setup 6\ISCC.exe'
    )
    $iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    $issFile = Join-Path $root 'installer\RavenHUD.iss'
    if ($iscc -and (Test-Path $issFile)) {
        Write-Host "Сборка установщика RavenHUD-Setup-$version.exe через Inno Setup..." -ForegroundColor Cyan
        & $iscc "/DMyAppVersion=$version" $issFile
        if ($LASTEXITCODE -ne 0) { throw "Ошибка Inno Setup (ISCC)." }
        $setupExe = Join-Path $root "dist\RavenHUD-Setup-$version.exe"
        if (Test-Path $setupExe) {
            $setupSize = [math]::Round((Get-Item $setupExe).Length / 1MB, 1)
            Write-Host "Установщик готов: $setupExe ($setupSize МБ)" -ForegroundColor Green
        }
    } else {
        Write-Host "Inno Setup не найден — установщик .exe пропущен (создан только ZIP)." -ForegroundColor Yellow
    }
}
finally {
    Pop-Location
}
