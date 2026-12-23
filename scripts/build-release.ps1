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

    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    $distDir = Split-Path -Parent $zipFile
    $zipName = Split-Path -Leaf $zipFile
    $zipSha = (Get-FileHash -LiteralPath $zipFile -Algorithm SHA256).Hash.ToLowerInvariant()
    $zipShaFile = "$zipFile.sha256"
    [System.IO.File]::WriteAllText($zipShaFile, "$zipSha  $zipName`n", $utf8NoBom)

    $sumsLines = [System.Collections.Generic.List[string]]::new()
    $sumsLines.Add("$zipSha  $zipName")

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
    $setupExe = $null
    $setupSha = $null
    $setupShaFile = $null
    if ($iscc -and (Test-Path $issFile)) {
        Write-Host "Сборка установщика RavenHUD-Setup-$version.exe через Inno Setup..." -ForegroundColor Cyan
        & $iscc "/DMyAppVersion=$version" $issFile
        if ($LASTEXITCODE -ne 0) { throw "Ошибка Inno Setup (ISCC)." }
        $candidateSetup = Join-Path $distDir "RavenHUD-Setup-$version.exe"
        if (Test-Path $candidateSetup) {
            $setupExe = $candidateSetup
            $setupName = Split-Path -Leaf $setupExe
            $setupSha = (Get-FileHash -LiteralPath $setupExe -Algorithm SHA256).Hash.ToLowerInvariant()
            $setupShaFile = "$setupExe.sha256"
            [System.IO.File]::WriteAllText($setupShaFile, "$setupSha  $setupName`n", $utf8NoBom)
            $sumsLines.Add("$setupSha  $setupName")

            $setupSize = [math]::Round((Get-Item $setupExe).Length / 1MB, 1)
            Write-Host "Установщик готов: $setupExe ($setupSize МБ)" -ForegroundColor Green
        }
    } else {
        Write-Host "Inno Setup не найден — установщик .exe пропущен (создан только ZIP)." -ForegroundColor Yellow
    }

    $sumsFile = Join-Path $distDir 'SHA256SUMS.txt'
    [System.IO.File]::WriteAllText($sumsFile, ($sumsLines -join "`n") + "`n", $utf8NoBom)

    Write-Host ""
    Write-Host "Контрольные суммы SHA-256:" -ForegroundColor Cyan
    Write-Host "  $zipSha  $zipName -> $zipShaFile"
    if ($setupExe) {
        Write-Host "  $setupSha  $(Split-Path -Leaf $setupExe) -> $setupShaFile"
    }
    Write-Host "  Сводный файл: $sumsFile"
}
finally {
    Pop-Location
}
