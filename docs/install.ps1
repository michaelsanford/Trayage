#Requires -Version 5.1
<#
.SYNOPSIS
    Downloads, verifies, and installs the latest Trayage release into
    %LOCALAPPDATA%\Programs\Trayage over TLS 1.3.

.EXAMPLE
    Invoke-WebRequest https://www.michaelsanford.com/Trayage/install.ps1 -OutFile install.ps1
    .\install.ps1
#>

& {
    Set-StrictMode -Version Latest
    $ErrorActionPreference = "Stop"

    $Repo           = "michaelsanford/Trayage"
    $ReleaseApiUrl  = "https://api.github.com/repos/$Repo/releases/latest"
    $DownloadPrefix = "https://github.com/$Repo/releases/download/"
    $SignerWorkflow = "$Repo/.github/workflows/release.yml"
    $OidcIssuer     = "https://token.actions.githubusercontent.com"
    $GhDownloadUrl  = "https://cli.github.com/"
    $CosignUrl      = "https://docs.sigstore.dev/cosign/system_config/installation/"

    function Write-Step([string]$Msg) { Write-Host "" ; Write-Host $Msg -ForegroundColor White }
    function Write-Pass([string]$Msg) { Write-Host "  [PASS] $Msg" -ForegroundColor Green }
    function Write-Skip([string]$Msg) { Write-Host "  [SKIP] $Msg" -ForegroundColor Yellow }
    function Write-Info([string]$Msg) { Write-Host "         $Msg" -ForegroundColor Cyan }
    function Write-Fail([string]$Msg) { Write-Host "  [FAIL] $Msg" -ForegroundColor Red }

    function Invoke-External([scriptblock]$Command) {
        $prev = $ErrorActionPreference
        $ErrorActionPreference = "Continue"
        try {
            $out = & $Command 2>&1
            return [pscustomobject]@{
                ExitCode = $LASTEXITCODE
                Output   = @($out | ForEach-Object { $_.ToString() })
            }
        }
        finally {
            $ErrorActionPreference = $prev
        }
    }

    function Get-TargetRid {
        try {
            if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq [System.Runtime.InteropServices.Architecture]::Arm64) {
                return "win-arm64"
            }
            return "win-x64"
        }
        catch {
            if ($env:PROCESSOR_ARCHITECTURE -eq "ARM64" -or $env:PROCESSOR_ARCHITEW6432 -eq "ARM64") {
                return "win-arm64"
            }
            return "win-x64"
        }
    }

    function Assert-DownloadUrl([string]$Url, [string]$AssetName) {
        if ([string]::IsNullOrWhiteSpace($Url) -or
            -not $Url.StartsWith($DownloadPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "Refusing unexpected download URL for '$AssetName': $Url"
        }
    }

    $tempRoot = Join-Path $env:TEMP ("trayage-install-" + [Guid]::NewGuid().ToString("N"))
    $prevSecurityProtocol = $null
    $restoreSecurityProtocol = $false

    try {
        if ([string]::IsNullOrWhiteSpace($env:LOCALAPPDATA) -or [string]::IsNullOrWhiteSpace($env:APPDATA)) {
            throw "LOCALAPPDATA or APPDATA is not set; cannot determine install location."
        }

        # Fixed per-user install location (separate from %APPDATA%\Trayage user data).
        $installDir = [System.IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA "Programs\Trayage"))

        $headers = @{
            "Accept"               = "application/vnd.github+json"
            "X-GitHub-Api-Version" = "2022-11-28"
            "User-Agent"           = "Trayage-Installer"
        }

        # Enforce TLS 1.3 only for all HTTPS requests.
        if ($PSVersionTable.PSVersion.Major -ge 7) {
            $httpCommon = @{
                Headers     = $headers
                SslProtocol = "Tls13"
            }
        }
        else {
            if (-not [Enum]::IsDefined([Net.SecurityProtocolType], "Tls13")) {
                throw "TLS 1.3 is not supported by this .NET runtime; upgrade to Windows 11 / PowerShell 7 or download manually from https://github.com/$Repo/releases/latest."
            }
            $prevSecurityProtocol = [Net.ServicePointManager]::SecurityProtocol
            [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls13
            $restoreSecurityProtocol = $true
            $httpCommon = @{
                Headers         = $headers
                UseBasicParsing = $true
            }
        }

        # 1. Resolve latest published release
        Write-Step "Finding latest Trayage release..."
        $rid = Get-TargetRid
        $release = Invoke-RestMethod -Uri $ReleaseApiUrl -Method Get @httpCommon
        $tag = [string]$release.tag_name
        if ($tag -notmatch '^v\d+\.\d+\.\d+$') {
            throw "Unexpected release tag '$tag' returned by GitHub."
        }
        Write-Pass "Latest release: $tag ($rid)"

        $zipName    = "trayage-$tag-$rid.zip"
        $bundleName = "$zipName.bundle"
        $assets     = @($release.assets)

        $zipAsset    = $assets | Where-Object { $_.name -eq $zipName }     | Select-Object -First 1
        $sumsAsset   = $assets | Where-Object { $_.name -eq "SHA256SUMS" } | Select-Object -First 1
        $bundleAsset = $assets | Where-Object { $_.name -eq $bundleName }  | Select-Object -First 1

        if (-not $zipAsset)  { throw "Release $tag does not contain $zipName." }
        if (-not $sumsAsset) { throw "Release $tag does not contain SHA256SUMS." }

        Assert-DownloadUrl -Url ([string]$zipAsset.browser_download_url)  -AssetName $zipName
        Assert-DownloadUrl -Url ([string]$sumsAsset.browser_download_url) -AssetName "SHA256SUMS"

        # 2. Download to isolated temp directory
        Write-Step "Downloading $zipName..."
        New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null

        $zipPath  = Join-Path $tempRoot $zipName
        $sumsPath = Join-Path $tempRoot "SHA256SUMS"

        $prevProgress = $ProgressPreference
        $ProgressPreference = "SilentlyContinue"
        try {
            Invoke-WebRequest -Uri ([string]$zipAsset.browser_download_url)  -OutFile $zipPath  @httpCommon
            Invoke-WebRequest -Uri ([string]$sumsAsset.browser_download_url) -OutFile $sumsPath @httpCommon
        }
        finally {
            $ProgressPreference = $prevProgress
        }
        Write-Pass "Downloaded $zipName and SHA256SUMS"

        # 3. Verify release integrity
        Write-Step "Verifying release..."

        # 3a. SHA-256 checksum (always runs)
        $expectedHash = $null
        foreach ($line in Get-Content -LiteralPath $sumsPath) {
            if ($line -match '^([0-9a-f]{64})\s+\*?([^\s/\\][^/\\]*)$' -and $Matches[2] -eq $zipName) {
                $expectedHash = $Matches[1]
                break
            }
        }
        if (-not $expectedHash) {
            throw "$zipName was not found in SHA256SUMS."
        }
        $actualHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actualHash -ne $expectedHash) {
            throw "SHA-256 checksum mismatch for $zipName (expected $expectedHash, got $actualHash)."
        }
        Write-Pass "SHA-256 checksum ($zipName)"

        # 3b. GitHub build provenance & SBOM attestation (optional: requires gh CLI)
        $sourceRef = "refs/tags/$tag"
        $ghCmd = Get-Command "gh" -ErrorAction SilentlyContinue
        if (-not $ghCmd) {
            Write-Skip "GitHub attestation verification skipped - gh CLI not available, you can download it here: $GhDownloadUrl"
        }
        else {
            $authCheck = Invoke-External { & gh auth status }
            if ($authCheck.ExitCode -ne 0) {
                Write-Skip "GitHub attestation verification skipped - gh CLI is not authenticated (run 'gh auth login'), or download it here: $GhDownloadUrl"
            }
            else {
                $sumAttest = Invoke-External {
                    & gh attestation verify $sumsPath --repo $Repo --signer-workflow $SignerWorkflow --source-ref $sourceRef
                }
                if ($sumAttest.ExitCode -ne 0) {
                    throw "SHA256SUMS provenance verification failed:`n$($sumAttest.Output -join "`n")"
                }
                Write-Pass "GitHub build provenance (SHA256SUMS)"

                $zipAttest = Invoke-External {
                    & gh attestation verify $zipPath --repo $Repo --signer-workflow $SignerWorkflow --source-ref $sourceRef
                }
                if ($zipAttest.ExitCode -ne 0) {
                    throw "$zipName provenance verification failed:`n$($zipAttest.Output -join "`n")"
                }
                Write-Pass "GitHub build provenance ($zipName)"

                $sbomAttest = Invoke-External {
                    & gh attestation verify $zipPath --repo $Repo --predicate-type "https://cyclonedx.org/bom" --signer-workflow $SignerWorkflow --source-ref $sourceRef
                }
                if ($sbomAttest.ExitCode -ne 0) {
                    throw "$zipName SBOM attestation verification failed:`n$($sbomAttest.Output -join "`n")"
                }
                Write-Pass "GitHub SBOM attestation ($zipName)"
            }
        }

        # 3c. Sigstore cosign keyless signature (optional: requires cosign CLI)
        $cosignCmd = @("cosign", "cosign-windows-amd64") |
            Where-Object { Get-Command $_ -ErrorAction SilentlyContinue } |
            Select-Object -First 1

        if (-not $cosignCmd) {
            Write-Skip "Cosign signature verification skipped - cosign CLI not available, you can download it here: $CosignUrl"
        }
        elseif (-not $bundleAsset) {
            throw "Release $tag does not contain $bundleName."
        }
        else {
            Assert-DownloadUrl -Url ([string]$bundleAsset.browser_download_url) -AssetName $bundleName
            $bundlePath = Join-Path $tempRoot $bundleName

            $prevProgress = $ProgressPreference
            $ProgressPreference = "SilentlyContinue"
            try {
                Invoke-WebRequest -Uri ([string]$bundleAsset.browser_download_url) -OutFile $bundlePath @httpCommon
            }
            finally {
                $ProgressPreference = $prevProgress
            }

            $identity = "https://github.com/$Repo/.github/workflows/release.yml@refs/tags/$tag"
            $cosignRes = Invoke-External {
                & $cosignCmd verify-blob `
                    --bundle $bundlePath `
                    --certificate-identity $identity `
                    --certificate-oidc-issuer $OidcIssuer `
                    $zipPath
            }
            if ($cosignRes.ExitCode -ne 0) {
                throw "Cosign signature verification failed for ${zipName}:`n$($cosignRes.Output -join "`n")"
            }
            Write-Pass "Cosign keyless signature ($zipName)"
        }

        # 4. Extract to staging, stop any running Trayage, and swap into fixed install location
        Write-Step "Installing Trayage $tag to $installDir..."
        $stagingDir = Join-Path $tempRoot "stage"
        Expand-Archive -LiteralPath $zipPath -DestinationPath $stagingDir -Force

        $stagedExe = Join-Path $stagingDir "Trayage.exe"
        if (-not (Test-Path -LiteralPath $stagedExe -PathType Leaf)) {
            throw "Archive $zipName did not contain Trayage.exe."
        }

        $running = @(Get-Process -Name "Trayage" -ErrorAction SilentlyContinue)
        if ($running.Count -gt 0) {
            Write-Info "Stopping running Trayage instance(s)..."
            $running | Stop-Process -Force
            foreach ($proc in $running) {
                try {
                    $null = $proc.WaitForExit(5000)
                }
                catch {
                    Write-Info "Finished waiting for exiting process."
                }
            }
        }

        $parentDir = Split-Path -Parent $installDir
        New-Item -ItemType Directory -Path $parentDir -Force | Out-Null

        $backupDir = $null
        if (Test-Path -LiteralPath $installDir) {
            $backupDir = "$installDir.bak-" + [Guid]::NewGuid().ToString("N")
            Move-Item -LiteralPath $installDir -Destination $backupDir
        }

        try {
            Move-Item -LiteralPath $stagingDir -Destination $installDir
            if ($backupDir -and (Test-Path -LiteralPath $backupDir)) {
                Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
        catch {
            if ($backupDir -and (Test-Path -LiteralPath $backupDir) -and -not (Test-Path -LiteralPath $installDir)) {
                Move-Item -LiteralPath $backupDir -Destination $installDir -ErrorAction SilentlyContinue
            }
            throw
        }

        Write-Pass "Installed to $installDir"

        # 5. Create/update Start Menu shortcut
        $installedExe = Join-Path $installDir "Trayage.exe"
        $shortcutPath = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs\Trayage.lnk"
        try {
            $wsh = New-Object -ComObject WScript.Shell
            $shortcut = $wsh.CreateShortcut($shortcutPath)
            $shortcut.TargetPath = $installedExe
            $shortcut.WorkingDirectory = $installDir
            $shortcut.Description = "Trayage - GitHub, Bitbucket & GitLab tray inbox"
            $shortcut.Save()
            Write-Pass "Start Menu shortcut updated"
        }
        catch {
            Write-Skip "Could not create Start Menu shortcut: $_"
        }

        # 6. Launch
        Write-Step "Launching Trayage $tag..."
        try {
            Start-Process -FilePath $installedExe -WorkingDirectory $installDir
            Write-Pass "Trayage is running in the system tray."
        }
        catch {
            Write-Skip "Installed successfully, but could not launch automatically: $_"
            Write-Info "Launch manually: $installedExe"
        }
    }
    catch {
        Write-Host ""
        Write-Fail "Installation aborted: $($_.Exception.Message)"
        $global:LASTEXITCODE = 1
    }
    finally {
        if ($restoreSecurityProtocol) {
            [Net.ServicePointManager]::SecurityProtocol = $prevSecurityProtocol
        }
        if (Test-Path -LiteralPath $tempRoot) {
            Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}
