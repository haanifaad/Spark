param(
    [string]$RepoRoot = "",
    [string]$ReportPath = ""
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
}
if ([string]::IsNullOrWhiteSpace($ReportPath)) {
    $ReportPath = Join-Path $RepoRoot "artifacts\SparkReleaseGateReport.json"
}

$srcRoot = Join-Path $RepoRoot "src"
$violations = [System.Collections.Generic.List[string]]::new()

function Add-Violation([string]$Category, [string]$Detail) {
    $violations.Add("[$Category] $Detail")
}

# 1. Required compliance & packaging files
$requiredFiles = @(
    "LICENSE",
    "THIRD_PARTY_NOTICES.md",
    "installer.iss",
    "src\OpenClaw.Tray.WinUI\Package.appxmanifest",
    "scripts\Stage-ArtCraftToolchain.ps1"
)
foreach ($rel in $requiredFiles) {
    $full = Join-Path $RepoRoot $rel
    if (-not (Test-Path -LiteralPath $full)) {
        Add-Violation "PackagingMissing" "Required release file missing: $rel"
    }
}

# 2. Check Stage-ArtCraftToolchain clean-brand flags
$stageScript = Join-Path $RepoRoot "scripts\Stage-ArtCraftToolchain.ps1"
if (Test-Path -LiteralPath $stageScript) {
    try {
        & $stageScript -CheckFlagsOnly | Out-Null
        if ($LASTEXITCODE -ne 0) {
            Add-Violation "CreativeStaging" "Stage-ArtCraftToolchain.ps1 -CheckFlagsOnly exited with code $LASTEXITCODE."
        }
    }
    catch {
        Add-Violation "CreativeStaging" "Stage-ArtCraftToolchain.ps1 -CheckFlagsOnly threw: $($_.Exception.Message)"
    }
}

# 3. Clean-room & license static scan on src/ (ignoring bin/obj)
$sourceFiles = Get-ChildItem -Path $srcRoot -Recurse -File |
    Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' -and $_.Extension -in @(".cs", ".xaml", ".csproj", ".props", ".targets", ".ps1", ".py", ".js", ".ts", ".json", ".html") }

foreach ($file in $sourceFiles) {
    $relPath = $file.FullName.Substring($RepoRoot.Length).TrimStart('\', '/')
    $lines = @(Get-Content -LiteralPath $file.FullName -ErrorAction SilentlyContinue)
    if ($lines.Count -eq 0) { continue }

    $isRejectionAllowlistedFile = $relPath -match 'VoiceModeConfigurationService\.cs$' -or $relPath -match 'VoiceModelContracts\.cs$'

    for ($i = 0; $i -lt $lines.Count; $i++) {
        $line = $lines[$i]
        $trimmed = $line.Trim()
        $lineNum = $i + 1
        $isCommentOnly = $trimmed.StartsWith("//") -or $trimmed.StartsWith("///") -or $trimmed.StartsWith("<!--") -or $trimmed.StartsWith("#")

        # Ban copyleft / non-commercial licenses or EdgeTTS in runtime code
        if (-not $isCommentOnly -and -not $isRejectionAllowlistedFile) {
            if ($line -match '(?i)\b(AGPL-3|GPL-3|LGPL-3|CC-BY-NC)\b') {
                Add-Violation "License" "$relPath`:$lineNum contains restricted license token '$($Matches[1])'."
            }
            if ($line -match '(?i)(edge-tts|edge_tts)') {
                Add-Violation "CleanRoomTTS" "$relPath`:$lineNum references prohibited LGPL edge-tts."
            }
        }

        # Ban Storytold brand assets & OpenMausBot/enterprise
        if (-not $isCommentOnly) {
            if ($line -match '(?i)docs[\\/]+brand[\\/]') {
                Add-Violation "CleanRoomBrand" "$relPath`:$lineNum references non-OSS Storytold docs/brand asset path."
            }
            if ($line -match '(?i)OpenMausBot[\\/]+enterprise') {
                Add-Violation "CleanRoomEnterprise" "$relPath`:$lineNum references non-OSS OpenMausBot/enterprise."
            }
        }

        # Ban untrusted Assembly.LoadFrom calls in code
        if (-not $isCommentOnly -and $line -match 'Assembly\.LoadFrom\s*\(') {
            Add-Violation "SecurityRE" "$relPath`:$lineNum calls prohibited Assembly.LoadFrom()."
        }

        # Ban empty-string SHA-256 constant as synthetic placeholder checksum
        if ($line -match 'e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855') {
            Add-Violation "IntegrityPlaceholder" "$relPath`:$lineNum contains empty-string SHA-256 placeholder constant."
        }

        # Ban blank "Active (PID: )" UI regression
        if ($line -match 'Active \(PID:\s*\)') {
            Add-Violation "UiRegression" "$relPath`:$lineNum contains blank 'Active (PID: )' string."
        }

        # Ban unguarded GetAwaiter().GetResult() in WinUI Pages
        if ($relPath -like 'src\OpenClaw.Tray.WinUI\Pages\*' -and -not $isCommentOnly -and $line -match 'GetAwaiter\(\)\.GetResult\(\)') {
            Add-Violation "WinUiDeadlock" "$relPath`:$lineNum calls blocking GetAwaiter().GetResult() inside WinUI Pages."
        }
    }
}

$passed = ($violations.Count -eq 0)
$report = [ordered]@{
    GeneratedUtc        = [DateTimeOffset]::UtcNow.ToString("o")
    RepoRoot            = $RepoRoot
    LicenseGatePassed   = $passed
    ViolationCount      = $violations.Count
    Violations          = $violations.ToArray()
    InstallerScript     = (Test-Path (Join-Path $RepoRoot "installer.iss"))
    AppxManifest        = (Test-Path (Join-Path $RepoRoot "src\OpenClaw.Tray.WinUI\Package.appxmanifest"))
    ThirdPartyNotices   = (Test-Path (Join-Path $RepoRoot "THIRD_PARTY_NOTICES.md"))
}

$reportDir = Split-Path -Parent $ReportPath
if (-not [string]::IsNullOrWhiteSpace($reportDir) -and -not (Test-Path -LiteralPath $reportDir)) {
    New-Item -ItemType Directory -Path $reportDir -Force | Out-Null
}
$report | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $ReportPath -Encoding UTF8

if (-not $passed) {
    Write-Error ("SPARK Release Gate FAILED with $($violations.Count) violation(s):`n" + ($violations -join "`n"))
    exit 1
}

Write-Output "SPARK Release Gate PASSED (0 violations). Report written to: $ReportPath"
exit 0
