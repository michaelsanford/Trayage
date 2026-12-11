#!/usr/bin/env pwsh
#Requires -Version 7
<#
.SYNOPSIS
    Verify a Trayage release: checksums, GitHub build provenance, cosign keyless signatures,
    and the CycloneDX SBOM.

.DESCRIPTION
    Downloads the release assets (by default, both Windows architectures) and checks:
      1. SHA256SUMS matches every downloaded file and has attested build provenance.
      2. gh attestation verify: each archive was built by this repository's release workflow at that tag.
      3. cosign verify-blob: each archive and the SBOM carry a keyless signature from that workflow at that tag.
      4. The SBOM is well-formed CycloneDX and is attested against the archives.

.PARAMETER Repo
    GitHub owner/repo slug. Default: michaelsanford/Trayage

.PARAMETER Tag
    Release tag to verify. Default: latest published release.

.PARAMETER Rid
    Optional runtime to verify: win-x64 or win-arm64.
    Default: empty (verifies all Windows architectures in the release).

.PARAMETER Force
    Re-download assets even if they already exist in downloads/<Tag>/.

.EXAMPLE
    ./Verify-Release.ps1
    ./Verify-Release.ps1 -Tag v1.0.0
    ./Verify-Release.ps1 -Tag v1.0.0 -Rid win-x64
#>
param(
    [ValidatePattern('^[A-Za-z0-9._-]+/[A-Za-z0-9._-]+$')]
    [string]$Repo = "michaelsanford/Trayage",
    [ValidatePattern('^(|v\d+\.\d+\.\d+)$')]
    [string]$Tag = "",
    [ValidateSet("", "win-x64", "win-arm64")]
    [string]$Rid = "",
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

# ── Helpers ───────────────────────────────────────────────────────────────────
function Invoke-Checked([scriptblock]$Command) {
    $prev = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        $output = & $Command 2>&1
        $code = $LASTEXITCODE
        return [pscustomobject]@{
            ExitCode = $code
            Output   = @($output | ForEach-Object { $_.ToString() })
        }
    }
    finally {
        $ErrorActionPreference = $prev
    }
}

function Write-Pass([string]$msg) { Write-Host "  [PASS] $msg" -ForegroundColor Green }
function Write-Fail([string]$msg) { Write-Host "  [FAIL] $msg" -ForegroundColor Red }
function Write-Info([string]$msg) { Write-Host "         $msg" -ForegroundColor Cyan }
function Write-Warn([string]$msg) { Write-Host "  [WARN] $msg" -ForegroundColor Yellow }
function Write-Header([string]$msg) {
    Write-Host ""
    Write-Host $msg -ForegroundColor White
    Write-Host ("─" * [Math]::Max($msg.Length, 60)) -ForegroundColor DarkGray
}

# ── Prerequisite check ────────────────────────────────────────────────────────
Write-Header "Checking prerequisites"

$prereqsFailed = $false

if (Get-Command "gh" -ErrorAction SilentlyContinue) {
    Write-Pass "gh"
} else {
    Write-Fail "gh not found"
    Write-Info "Install: winget install GitHub.cli"
    $prereqsFailed = $true
}

# winget installs cosign as "cosign-windows-amd64" rather than "cosign".
$cosignCmd = @("cosign", "cosign-windows-amd64") |
    Where-Object { Get-Command $_ -ErrorAction SilentlyContinue } |
    Select-Object -First 1
if ($cosignCmd) {
    Write-Pass "cosign ($cosignCmd)"
} else {
    Write-Fail "cosign not found"
    Write-Info "Install: go install github.com/sigstore/cosign/v2/cmd/cosign@latest"
    Write-Info "     or: winget install sigstore.cosign"
    $prereqsFailed = $true
}

# Optional: cyclonedx-cli enables formal JSON schema validation of the SBOM.
$hasCycloneDX = [bool](Get-Command "cyclonedx" -ErrorAction SilentlyContinue)
if ($hasCycloneDX) {
    Write-Pass "cyclonedx-cli (schema validation enabled)"
} else {
    Write-Warn "cyclonedx-cli not found — skipping formal schema validation"
    Write-Info "Install: winget install CycloneDX.CLI"
}

if ($prereqsFailed) {
    Write-Host ""
    Write-Host "  Install the missing required tools and re-run." -ForegroundColor Red
    exit 1
}

# ── Resolve release ───────────────────────────────────────────────────────────
Write-Header "Fetching release metadata"

$ghViewArgs = @("release", "view")
if ($Tag) { $ghViewArgs += $Tag }
$ghViewArgs += @("--repo", $Repo, "--json", "tagName,assets")

$viewRes = Invoke-Checked { & gh @ghViewArgs }
if ($viewRes.ExitCode -ne 0) {
    Write-Fail "Could not fetch release$(if ($Tag) { " $Tag" }): $($viewRes.Output -join ' ')"
    exit 1
}
$release = ($viewRes.Output -join "`n") | ConvertFrom-Json
$resolvedTag = if ($release.PSObject.Properties["tagName"]) { [string]$release.tagName } else { "" }
if ($resolvedTag -notmatch '^v\d+\.\d+\.\d+$') {
    Write-Fail "Release tag '$resolvedTag' does not match vX.Y.Z"
    exit 1
}
if ($Tag -and ($resolvedTag -cne $Tag)) {
    Write-Fail "Release tag '$resolvedTag' does not match requested '$Tag'"
    exit 1
}
$Tag = $resolvedTag
$scope = if ($Rid) { $Rid } else { "all architectures" }
$assets = if ($release.PSObject.Properties["assets"] -and $null -ne $release.assets) { @($release.assets) } else { @() }

Write-Pass "Release: $Tag ($($assets.Count) assets); verifying $scope"

# Archives are named trayage-<tag>-<rid>.zip; each has a sibling .bundle.
$archivePattern = '^trayage-.+-win-(x64|arm64)\.zip$'
$wanted = @($assets | Where-Object {
    $n = [string]$_.name
    $base = $n -replace '\.bundle$', ''
    ($n -eq "SHA256SUMS") -or
    ($base -like "*-sbom.cdx.json") -or
    (($base -match $archivePattern) -and (-not $Rid -or $base -like "trayage-$Tag-$Rid.zip"))
})

$archiveCount = @($wanted | Where-Object { $_.name -match $archivePattern }).Count
if ($archiveCount -eq 0) {
    Write-Fail "No archives found for $scope in $Tag"
    exit 1
}

# ── Download assets ───────────────────────────────────────────────────────────
$downloadDir = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "downloads" $Tag))
$downloadPrefix = $downloadDir.TrimEnd([System.IO.Path]::DirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar
Write-Header "Downloading assets to $downloadDir"
New-Item -ItemType Directory -Force -Path $downloadDir | Out-Null

$wantedNames = [System.Collections.Generic.List[string]]::new()
foreach ($asset in $wanted) {
    $name = [string]$asset.name
    if ($name -notmatch '^[A-Za-z0-9._-]+$' -or $name -in @(".", "..")) {
        Write-Fail "Unsafe asset name: '$name'"
        exit 1
    }
    $dest = [System.IO.Path]::GetFullPath((Join-Path $downloadDir $name))
    if (-not $dest.StartsWith($downloadPrefix, [System.StringComparison]::Ordinal)) {
        Write-Fail "Asset path escapes download directory: '$name'"
        exit 1
    }
    $wantedNames.Add($name)
    if ((Test-Path -LiteralPath $dest -PathType Leaf) -and -not $Force) {
        Write-Info "Cached:      $name"
        continue
    }
    Write-Info "Downloading: $name"
    $dlRes = Invoke-Checked { & gh release download $Tag --repo $Repo --pattern $name --dir $downloadDir --clobber }
    if ($dlRes.ExitCode -ne 0) {
        Write-Fail "Download failed: $name"
        $dlRes.Output | ForEach-Object { Write-Host "         $_" -ForegroundColor DarkRed }
        exit 1
    }
}
Write-Pass "All assets ready"

$downloadedFiles = @($wantedNames | ForEach-Object { Get-Item -LiteralPath (Join-Path $downloadDir $_) -ErrorAction SilentlyContinue } | Where-Object { $_ -is [System.IO.FileInfo] })
$archives = @($downloadedFiles | Where-Object { $_.Name -match $archivePattern } | Sort-Object Name)
$sbomFile = $downloadedFiles | Where-Object { $_.Name -like "*-sbom.cdx.json" } | Select-Object -First 1
$sumsFile = Join-Path $downloadDir "SHA256SUMS"

if ($archives.Count -eq 0) {
    Write-Fail "No .zip archives found in $downloadDir"
    exit 1
}

# ── Result tracking ───────────────────────────────────────────────────────────
$checksumsPassed   = $true
$attestationPassed = $true
$cosignPassed      = $true
$sbomPassed        = $true
$signerWorkflow    = "$Repo/.github/workflows/release.yml"
$sourceRef         = "refs/tags/$Tag"

# ─────────────────────────────────────────────────────────────────────────────
# 1. Checksums (SHA256SUMS)
# ─────────────────────────────────────────────────────────────────────────────
Write-Header "1/4  Checksums  (SHA256SUMS)"

if (-not (Test-Path -LiteralPath $sumsFile -PathType Leaf)) {
    Write-Fail "SHA256SUMS is missing"
    $checksumsPassed = $false
} else {
    $sums = @{}
    $lineNo = 0
    foreach ($line in Get-Content -LiteralPath $sumsFile) {
        $lineNo++
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        if ($line -notmatch '^([0-9a-f]{64})\s+\*?([^\s/\\][^/\\]*)$') {
            Write-Fail "Malformed SHA256SUMS line $lineNo"
            $checksumsPassed = $false
            continue
        }
        $fileName = $Matches[2]
        if ($sums.ContainsKey($fileName)) {
            Write-Fail "Duplicate SHA256SUMS entry for $fileName"
            $checksumsPassed = $false
            continue
        }
        $sums[$fileName] = $Matches[1]
    }
    foreach ($file in ($downloadedFiles | Where-Object Name -ne "SHA256SUMS" | Sort-Object Name)) {
        if (-not $sums.ContainsKey($file.Name)) {
            Write-Fail "$($file.Name) is not listed in SHA256SUMS"
            $checksumsPassed = $false
            continue
        }
        $expected = $sums[$file.Name]
        $actual = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -eq $expected) { Write-Pass $file.Name } else { Write-Fail "$($file.Name) checksum mismatch"; $checksumsPassed = $false }
    }
    $sumAttest = Invoke-Checked { & gh attestation verify $sumsFile --repo $Repo --signer-workflow $signerWorkflow --source-ref $sourceRef }
    if ($sumAttest.ExitCode -eq 0) {
        Write-Pass "SHA256SUMS provenance"
    } else {
        Write-Fail "SHA256SUMS provenance"
        $sumAttest.Output | ForEach-Object { Write-Host "         $_" -ForegroundColor DarkRed }
        $checksumsPassed = $false
    }
}

# ─────────────────────────────────────────────────────────────────────────────
# 2. GitHub Build Provenance
# ─────────────────────────────────────────────────────────────────────────────
Write-Header "2/4  GitHub Attestation  (gh attestation verify)"

foreach ($zip in $archives) {
    Write-Info "Subject: $($zip.Name)"
    $res = Invoke-Checked { & gh attestation verify $zip.FullName --repo $Repo --signer-workflow $signerWorkflow --source-ref $sourceRef }
    if ($res.ExitCode -eq 0) {
        Write-Pass $zip.Name
    } else {
        Write-Fail $zip.Name
        $res.Output | ForEach-Object { Write-Host "         $_" -ForegroundColor DarkRed }
        $attestationPassed = $false
    }
}

# ─────────────────────────────────────────────────────────────────────────────
# 3. Cosign keyless verify-blob
# ─────────────────────────────────────────────────────────────────────────────
Write-Header "3/4  Cosign Keyless Signature  ($cosignCmd verify-blob)"

# The certificate identity is the exact workflow ref that signed the asset.
$workflowRef = "https://github.com/$Repo/.github/workflows/release.yml@refs/tags/$Tag"
$oidcIssuer  = "https://token.actions.githubusercontent.com"

Write-Info "Certificate identity: $workflowRef"
Write-Info "OIDC issuer:          $oidcIssuer"

$signed = @($archives) + @($sbomFile | Where-Object { $_ })
foreach ($file in $signed) {
    $bundlePath = "$($file.FullName).bundle"

    if (-not (Test-Path -LiteralPath $bundlePath -PathType Leaf)) {
        Write-Fail "$($file.Name) — bundle file not found: $($file.Name).bundle"
        $cosignPassed = $false
        continue
    }

    Write-Info "Subject: $($file.Name)"
    $res = Invoke-Checked {
        & $cosignCmd verify-blob `
            --bundle $bundlePath `
            --certificate-identity $workflowRef `
            --certificate-oidc-issuer $oidcIssuer `
            $file.FullName
    }

    if ($res.ExitCode -eq 0) {
        Write-Pass $file.Name
    } else {
        Write-Fail $file.Name
        $res.Output | ForEach-Object { Write-Host "         $_" -ForegroundColor DarkRed }
        $cosignPassed = $false
    }
}

# ─────────────────────────────────────────────────────────────────────────────
# 4. SBOM Validation (CycloneDX)
# ─────────────────────────────────────────────────────────────────────────────
Write-Header "4/4  SBOM Integrity  (CycloneDX JSON)"

if (-not $sbomFile) {
    Write-Fail "No *-sbom.cdx.json found in $downloadDir"
    $sbomPassed = $false
} else {
    Write-Info "File: $($sbomFile.Name)"

    # a) Valid JSON
    $sbom = $null
    try {
        $sbom = Get-Content -LiteralPath $sbomFile.FullName -Raw | ConvertFrom-Json -ErrorAction Stop
        Write-Pass "Valid JSON"
    } catch {
        Write-Fail "Not valid JSON: $_"
        $sbomPassed = $false
    }

    if ($null -ne $sbom) {
        # b) CycloneDX format marker
        $bomProp = $sbom.PSObject.Properties["bomFormat"]
        $bomFormat = if ($null -ne $bomProp) { [string]$bomProp.Value } else { "" }
        if ($bomFormat -eq "CycloneDX") {
            Write-Pass "bomFormat = CycloneDX"
        } else {
            Write-Fail "Unexpected bomFormat: '$bomFormat'"
            $sbomPassed = $false
        }

        # c) specVersion present
        $specProp = $sbom.PSObject.Properties["specVersion"]
        $specVersion = if ($null -ne $specProp) { [string]$specProp.Value } else { "" }
        if ($specVersion) {
            Write-Pass "specVersion = $specVersion"
        } else {
            Write-Fail "Missing specVersion"
            $sbomPassed = $false
        }

        # d) Non-empty component list
        $compProp = $sbom.PSObject.Properties["components"]
        $compCount = if ($null -ne $compProp -and $null -ne $compProp.Value) { @($compProp.Value).Count } else { 0 }
        if ($compCount -gt 0) {
            Write-Pass "$compCount dependency components listed"
        } else {
            Write-Fail "No components found — SBOM may be empty or malformed"
            $sbomPassed = $false
        }

        # e) cyclonedx-cli schema validation (when installed)
        if ($hasCycloneDX) {
            Write-Info "Running: cyclonedx validate"
            $res = Invoke-Checked { & cyclonedx validate --input-file $sbomFile.FullName --input-format json }
            if ($res.ExitCode -eq 0) {
                Write-Pass "cyclonedx-cli schema validation"
            } else {
                Write-Fail "cyclonedx-cli schema validation failed"
                $res.Output | ForEach-Object { Write-Host "         $_" -ForegroundColor DarkRed }
                $sbomPassed = $false
            }
        }
    }

    # f) SBOM attestation bound to each archive
    foreach ($zip in $archives) {
        $sbomAttest = Invoke-Checked {
            & gh attestation verify $zip.FullName --repo $Repo --predicate-type "https://cyclonedx.org/bom" --signer-workflow $signerWorkflow --source-ref $sourceRef
        }
        if ($sbomAttest.ExitCode -eq 0) {
            Write-Pass "SBOM attested for $($zip.Name)"
        } else {
            Write-Fail "No SBOM attestation for $($zip.Name)"
            $sbomAttest.Output | ForEach-Object { Write-Host "         $_" -ForegroundColor DarkRed }
            $sbomPassed = $false
        }
    }
}

# ── Summary ───────────────────────────────────────────────────────────────────
Write-Header "Summary  —  $Tag ($scope)"

$overallPass = $true
if ($checksumsPassed)   { Write-Pass "Checksums          (SHA256SUMS)"           } else { Write-Fail "Checksums          (SHA256SUMS)";           $overallPass = $false }
if ($attestationPassed) { Write-Pass "GitHub Attestation (gh attestation verify)" } else { Write-Fail "GitHub Attestation (gh attestation verify)"; $overallPass = $false }
if ($cosignPassed)      { Write-Pass "Cosign Signature   (cosign verify-blob)"    } else { Write-Fail "Cosign Signature   (cosign verify-blob)";    $overallPass = $false }
if ($sbomPassed)        { Write-Pass "SBOM Integrity     (CycloneDX)"             } else { Write-Fail "SBOM Integrity     (CycloneDX)";             $overallPass = $false }

Write-Host ""
if ($overallPass) {
    Write-Host "  Release $Tag passed all verification checks." -ForegroundColor Green
    exit 0
} else {
    Write-Host "  One or more checks failed. See details above." -ForegroundColor Red
    exit 1
}
