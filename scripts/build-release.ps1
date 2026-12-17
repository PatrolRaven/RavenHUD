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

    $targetDir = Join-Path $root $OutDir
    $zipFile = Join-Path $root $ZipPath
    if (Test-Path $targetDir) { Remove-Item $targetDir -Recurse -Force }
    if (Test-Path $zipFile) { Remove-Item $zipFile -Force }

    Write-Host "Сборка компактного single-file релиза RavenHUD (win-x64, без зависимости от Python)..." -ForegroundColor Cyan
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
    Write-Host "Релиз готов: $targetDir ($($files.Count) файлов)" -ForegroundColor Green
    Write-Host "Архив для GitHub Releases: $zipFile ($zipSize МБ)" -ForegroundColor Green
    $files | Select-Object @{N='RelativePath';E={$_.FullName.Substring($targetDir.Length + 1)}}, Length | Format-Table -AutoSize
}
finally {
    Pop-Location
}
