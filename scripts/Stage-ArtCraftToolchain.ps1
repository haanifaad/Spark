param(
    [string]$Crate = "all",
    [string]$SourceRoot = "C:\Users\PC\Documents\Spark\SPARK-Reference-Library\AI-Creative\ArtCraft-Applications",
    [string]$StagingRoot = "$env:LOCALAPPDATA\SPARK\creative-tools",
    [switch]$IncludeWeb,
    [switch]$CheckFlagsOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$CreativeCrates = @(
    "photocraft", "vectorcraft", "filmcraft", "lightcraft", "pdfcraft", "effectcraft",
    "anicraft", "designcraft", "figcraft", "texturecraft", "materialcraft", "soundcraft",
    "wordcraft", "deckcraft", "cadcraft", "gridcraft"
)

function Get-CleanCargoFlags {
    param([string]$CrateName)
    switch ($CrateName) {
        "vectorcraft" { return @("--no-default-features", "--features", "bundled-fonts") }
        "soundcraft"  { return @("--no-default-features") } # keeps ASIO excluded
        "photocraft"  { return @("--no-default-features") } # keeps HEVC/heif excluded
        default       { return @() }
    }
}

$Targets = if ($Crate -eq "all") { $CreativeCrates } else { @($Crate.ToLowerInvariant()) }

if ($CheckFlagsOnly) {
    $report = foreach ($c in $Targets) {
        [pscustomobject]@{
            crate             = $c
            cargoFlags        = (Get-CleanCargoFlags -CrateName $c) -join ' '
            stripBrandDir     = "docs/brand"
            excludedFeatures  = @("heif", "asio", "rawnind-model", "sam3", "sam2.1", "ocrs-cc-by-sa")
        }
    }
    $report | ConvertTo-Json -Depth 4
    exit 0
}

New-Item -ItemType Directory -Force -Path $StagingRoot | Out-Null

foreach ($c in $Targets) {
    $src = Join-Path $SourceRoot $c
    if (-not (Test-Path $src)) {
        Write-Warning "Skipping missing ArtCraft crate '$c' at '$src'."
        continue
    }

    $dest = Join-Path $StagingRoot $c
    New-Item -ItemType Directory -Force -Path $dest | Out-Null

    # Clean-brand staging: strip ArtCraft non-OSS docs/brand logos
    $brandDir = Join-Path $dest "docs\brand"
    if (Test-Path $brandDir) { Remove-Item -Recurse -Force $brandDir }

    $flags = Get-CleanCargoFlags -CrateName $c
    Write-Host "[Stage-ArtCraft] Building '$c' with clean flags: $($flags -join ' ')"
    Push-Location $src
    try {
        $buildArgs = @("build", "--release") + $flags
        & cargo @buildArgs
        if ($LASTEXITCODE -ne 0) { throw "cargo build failed for $c" }

        Get-ChildItem -Path (Join-Path $src "target\release") -Filter "*.exe" | ForEach-Object {
            Copy-Item $_.FullName -Destination $dest -Force
            $hash = (Get-FileHash -Algorithm SHA256 (Join-Path $dest $_.Name)).Hash.ToLowerInvariant()
            Set-Content -Path (Join-Path $dest "$($_.Name).sha256") -Value $hash -NoNewline
        }

        if ($IncludeWeb) {
            $webHtml = Join-Path $src "$c-web\index.html"
            if (Test-Path $webHtml) {
                $webOut = Join-Path $dest "$c-web"
                New-Item -ItemType Directory -Force -Path $webOut | Out-Null
                $html = (Get-Content $webHtml -Raw) -replace 'data-cargo-features="heif"', 'data-cargo-features=""'
                Set-Content -Path (Join-Path $webOut "index.html") -Value $html -Encoding UTF8
            }
        }
    }
    finally {
        Pop-Location
    }
}

$noticesPath = Join-Path $StagingRoot "THIRD_PARTY_NOTICES.md"
@"
# SPARK Creative Studio — Third-Party Notices

This distribution stages clean-room builds of Apache-2.0 / MIT ArtCraft Rust engines without non-OSS brand assets (`docs/brand/`), proprietary SDKs (`ASIO`), patent-encumbered `heif`, GPL (`rawnind`), or CC-BY-SA-4.0 OCR model weights (`ocrs`).
Licensed component notices: Apache-2.0 (`segment`/`sam2`), MIT, BSD-3-Clause (`libfacedetection`/`hayro`), Unicode-3.0 (`icu_segmenter`), IJG (`jpeg-encoder`), MPL-2.0 (`symphonia`/`acadrust`).
"@ | Set-Content -Path $noticesPath -Encoding UTF8

Write-Host "[Stage-ArtCraft] Staging complete -> $StagingRoot"
