param(
    [Parameter(Mandatory)]
    [string] $Assets,
    [string] $Manifest = (Join-Path $PSScriptRoot 'survivor-catalog.json')
)

$ErrorActionPreference = 'Stop'
$catalog = Get-Content -LiteralPath $Manifest -Raw -Encoding UTF8 | ConvertFrom-Json
$directory = (New-Item -ItemType Directory -Path (Join-Path $Assets 'catalog') -Force).FullName
foreach ($perk in $catalog.perks) {
    $destination = Join-Path $directory $perk.image
    if ((Test-Path -LiteralPath $destination -PathType Leaf) -and
        (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -eq $perk.sha256) {
        continue
    }

    $staged = Join-Path $directory ("$([guid]::NewGuid()).download")
    try {
        Invoke-WebRequest -Uri ($catalog.assetBaseUrl + $perk.image) -UseBasicParsing -OutFile $staged -TimeoutSec 30
        if ((Get-FileHash -LiteralPath $staged -Algorithm SHA256).Hash -ne $perk.sha256) {
            throw "Checksum mismatch for $($perk.image)"
        }
        Move-Item -LiteralPath $staged -Destination $destination -Force
    } finally {
        if (Test-Path -LiteralPath $staged -PathType Leaf) {
            Remove-Item -LiteralPath $staged
        }
    }
}
Write-Output "Verified $($catalog.perks.Count) survivor perk icons in $directory"
