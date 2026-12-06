#!/usr/bin/env pwsh
#Requires -Version 7
<#
.SYNOPSIS
    Verify a Stoat release: checksums, GitHub build provenance, cosign keyless signatures and the CycloneDX SBOM.

.DESCRIPTION
    Downloads the release assets for one runtime (by default, the machine running the script) and checks:
      1. SHA256SUMS matches every downloaded file.
      2. gh attestation verify: each installer was built by this repository's release workflow.
      3. cosign verify-blob: each installer and the SBOM carry a keyless signature from that workflow at that tag.
      4. The SBOM is well-formed CycloneDX and is attested against the installers.

.PARAMETER Repo
    GitHub owner/repo. Default: michaelsanford/Stoat

.PARAMETER Tag
    Release tag to verify. Default: the latest published release.

.PARAMETER Rid
    Runtime to verify: win-x64, win-arm64, osx-arm64, osx-x64, linux-x64 or linux-arm64.
    Default: the runtime of this machine.

.PARAMETER All
    Verify every runtime's assets (downloads about 1 GB).

.PARAMETER Force
    Download again even when a file is already in downloads/.

.EXAMPLE
    ./Verify-Release.ps1
    ./Verify-Release.ps1 -Tag v1.0.0 -Rid linux-x64
    ./Verify-Release.ps1 -All
#>
param(
    [ValidatePattern('^[A-Za-z0-9._-]+/[A-Za-z0-9._-]+$')]
    [string]$Repo = "michaelsanford/Stoat",
    [ValidatePattern('^(|v\d+\.\d+\.\d+)$')]
    [string]$Tag = "",
    [ValidateSet("", "win-x64", "win-arm64", "osx-arm64", "osx-x64", "linux-x64", "linux-arm64")]
    [string]$Rid = "",
    [switch]$All,
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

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
    Write-Host ("-" * [Math]::Max($msg.Length, 60)) -ForegroundColor DarkGray
}

function Get-CurrentRid {
    $arch = switch ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture) {
        "Arm64" { "arm64" }
        default { "x64" }
    }
    if ($IsWindows) { return "win-$arch" }
    if ($IsMacOS) { return "osx-$arch" }
    return "linux-$arch"
}

# Prerequisites
Write-Header "Checking prerequisites"
$missing = $false

if (Get-Command "gh" -ErrorAction SilentlyContinue) {
    Write-Pass "gh"
} else {
    Write-Fail "gh not found"
    Write-Info "Install: winget install GitHub.cli   |   brew install gh   |   https://cli.github.com/"
    $missing = $true
}

# winget installs cosign as "cosign-windows-amd64" rather than "cosign".
$cosign = @("cosign", "cosign-windows-amd64") |
    Where-Object { Get-Command $_ -ErrorAction SilentlyContinue } |
    Select-Object -First 1
if ($cosign) {
    Write-Pass "cosign ($cosign)"
} else {
    Write-Fail "cosign not found"
    Write-Info "Install: winget install sigstore.cosign   |   brew install cosign"
    $missing = $true
}

$hasCycloneDX = [bool](Get-Command "cyclonedx" -ErrorAction SilentlyContinue)
if ($hasCycloneDX) {
    Write-Pass "cyclonedx-cli (schema validation on)"
} else {
    Write-Warn "cyclonedx-cli not found; skipping formal schema validation"
    Write-Info "Install: winget install CycloneDX.CLI"
}

if ($missing) {
    Write-Host ""
    Write-Host "  Install the missing tools and run again." -ForegroundColor Red
    exit 1
}

# Release
Write-Header "Fetching release metadata"
$viewArgs = @("release", "view")
if ($Tag) { $viewArgs += $Tag }
$viewArgs += @("--repo", $Repo, "--json", "tagName,assets")
$viewRes = Invoke-Checked { & gh @viewArgs }
if ($viewRes.ExitCode -ne 0) {
    Write-Fail "Could not read the release$(if ($Tag) { " $Tag" }): $($viewRes.Output -join ' ')"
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
if (-not $Rid) { $Rid = Get-CurrentRid }
$scope = if ($All) { "every runtime" } else { $Rid }
$assets = if ($release.PSObject.Properties["assets"] -and $null -ne $release.assets) { @($release.assets) } else { @() }
Write-Pass "Release $Tag ($($assets.Count) assets); verifying $scope"

# Installers are named stoat-<tag>-<rid>-Setup.exe, -Setup.pkg, -Portable.zip or .AppImage; each has a .bundle.
$installerPattern = '^stoat-.+-(win|osx|linux)-(x64|arm64)(-Setup\.exe|-Setup\.pkg|-Portable\.zip|\.AppImage)$'
$wanted = @($assets | Where-Object {
    $n = [string]$_.name
    $base = $n -replace '\.bundle$', ''
    ($n -eq "SHA256SUMS") -or
    ($base -like "*-sbom.cdx.json") -or
    (($base -match $installerPattern) -and ($All -or $base -like "stoat-$Tag-$Rid*"))
})

$installerCount = @($wanted | Where-Object { $_.name -match $installerPattern }).Count
if ($installerCount -eq 0) {
    Write-Fail "No installers for $scope in $Tag"
    exit 1
}

# Download
$downloadDir = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "downloads" $Tag))
$downloadPrefix = $downloadDir.TrimEnd([System.IO.Path]::DirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar
Write-Header "Downloading to $downloadDir"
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

$downloadedFiles = @($wantedNames | ForEach-Object { Get-Item -LiteralPath (Join-Path $downloadDir $_) -ErrorAction SilentlyContinue } | Where-Object { $_ -is [System.IO.FileInfo] })
$installers = @($downloadedFiles | Where-Object { $_.Name -match $installerPattern } | Sort-Object Name)
$sbom = $downloadedFiles | Where-Object { $_.Name -like "*-sbom.cdx.json" } | Select-Object -First 1
$sumsFile = Join-Path $downloadDir "SHA256SUMS"

$checksumsOk = $true
$attestOk = $true
$cosignOk = $true
$sbomOk = $true
$signerWorkflow = "$Repo/.github/workflows/release.yml"
$sourceRef = "refs/tags/$Tag"

# 1. Checksums
Write-Header "1/4  Checksums  (SHA256SUMS)"
if (-not (Test-Path -LiteralPath $sumsFile -PathType Leaf)) {
    Write-Fail "SHA256SUMS is missing"
    $checksumsOk = $false
} else {
    $sums = @{}
    $lineNo = 0
    foreach ($line in Get-Content -LiteralPath $sumsFile) {
        $lineNo++
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        if ($line -notmatch '^([0-9a-f]{64})\s+\*?([^\s/\\][^/\\]*)$') {
            Write-Fail "Malformed SHA256SUMS line $lineNo"
            $checksumsOk = $false
            continue
        }
        $fileName = $Matches[2]
        if ($sums.ContainsKey($fileName)) {
            Write-Fail "Duplicate SHA256SUMS entry for $fileName"
            $checksumsOk = $false
            continue
        }
        $sums[$fileName] = $Matches[1]
    }
    foreach ($file in ($downloadedFiles | Where-Object Name -ne "SHA256SUMS" | Sort-Object Name)) {
        if (-not $sums.ContainsKey($file.Name)) {
            Write-Fail "$($file.Name) is not listed"
            $checksumsOk = $false
            continue
        }
        $expected = $sums[$file.Name]
        $actual = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -eq $expected) { Write-Pass $file.Name } else { Write-Fail "$($file.Name) does not match"; $checksumsOk = $false }
    }
    $sumAttest = Invoke-Checked { & gh attestation verify $sumsFile --repo $Repo --signer-workflow $signerWorkflow --source-ref $sourceRef }
    if ($sumAttest.ExitCode -eq 0) {
        Write-Pass "SHA256SUMS provenance"
    } else {
        Write-Fail "SHA256SUMS provenance"
        $sumAttest.Output | ForEach-Object { Write-Host "         $_" -ForegroundColor DarkRed }
        $checksumsOk = $false
    }
}

# 2. Build provenance
Write-Header "2/4  Build provenance  (gh attestation verify)"
foreach ($file in $installers) {
    $res = Invoke-Checked { & gh attestation verify $file.FullName --repo $Repo --signer-workflow $signerWorkflow --source-ref $sourceRef }
    if ($res.ExitCode -eq 0) {
        Write-Pass $file.Name
    } else {
        Write-Fail $file.Name
        $res.Output | ForEach-Object { Write-Host "         $_" -ForegroundColor DarkRed }
        $attestOk = $false
    }
}

# 3. Signatures
Write-Header "3/4  Signatures  ($cosign verify-blob)"
# The certificate identity is the release workflow at this tag.
$identity = "https://github.com/$Repo/.github/workflows/release.yml@refs/tags/$Tag"
$issuer = "https://token.actions.githubusercontent.com"
Write-Info "Identity: $identity"
Write-Info "Issuer:   $issuer"
$signed = @($installers) + @($sbom | Where-Object { $_ })
foreach ($file in $signed) {
    $bundle = "$($file.FullName).bundle"
    if (-not (Test-Path -LiteralPath $bundle -PathType Leaf)) {
        Write-Fail "$($file.Name): no .bundle"
        $cosignOk = $false
        continue
    }
    $res = Invoke-Checked { & $cosign verify-blob --bundle $bundle --certificate-identity $identity --certificate-oidc-issuer $issuer $file.FullName }
    if ($res.ExitCode -eq 0) {
        Write-Pass $file.Name
    } else {
        Write-Fail $file.Name
        $res.Output | ForEach-Object { Write-Host "         $_" -ForegroundColor DarkRed }
        $cosignOk = $false
    }
}

# 4. SBOM
Write-Header "4/4  SBOM  (CycloneDX)"
if (-not $sbom) {
    Write-Fail "No *-sbom.cdx.json in the release"
    $sbomOk = $false
} else {
    $doc = $null
    try {
        $doc = Get-Content -LiteralPath $sbom.FullName -Raw | ConvertFrom-Json -ErrorAction Stop
        Write-Pass "Valid JSON"
    } catch {
        Write-Fail "Not valid JSON: $_"
        $sbomOk = $false
    }
    if ($null -ne $doc) {
        $bomProp = $doc.PSObject.Properties["bomFormat"]
        $bomFormat = if ($null -ne $bomProp) { [string]$bomProp.Value } else { "" }
        if ($bomFormat -eq "CycloneDX") { Write-Pass "bomFormat = CycloneDX" } else { Write-Fail "bomFormat is '$bomFormat'"; $sbomOk = $false }

        $specProp = $doc.PSObject.Properties["specVersion"]
        $specVersion = if ($null -ne $specProp) { [string]$specProp.Value } else { "" }
        if ($specVersion) { Write-Pass "specVersion = $specVersion" } else { Write-Fail "specVersion is missing"; $sbomOk = $false }

        $compProp = $doc.PSObject.Properties["components"]
        $count = if ($null -ne $compProp -and $null -ne $compProp.Value) { @($compProp.Value).Count } else { 0 }
        if ($count -gt 0) { Write-Pass "$count components" } else { Write-Fail "No components"; $sbomOk = $false }

        if ($hasCycloneDX) {
            $schemaRes = Invoke-Checked { & cyclonedx validate --input-file $sbom.FullName --input-format json }
            if ($schemaRes.ExitCode -eq 0) {
                Write-Pass "Schema"
            } else {
                Write-Fail "Schema"
                $schemaRes.Output | ForEach-Object { Write-Host "         $_" -ForegroundColor DarkRed }
                $sbomOk = $false
            }
        }
    }
    foreach ($file in $installers) {
        $sbomAttest = Invoke-Checked { & gh attestation verify $file.FullName --repo $Repo --predicate-type "https://cyclonedx.org/bom" --signer-workflow $signerWorkflow --source-ref $sourceRef }
        if ($sbomAttest.ExitCode -eq 0) {
            Write-Pass "SBOM attested for $($file.Name)"
        } else {
            Write-Fail "No SBOM attestation for $($file.Name)"
            $sbomAttest.Output | ForEach-Object { Write-Host "         $_" -ForegroundColor DarkRed }
            $sbomOk = $false
        }
    }
}

# Summary
Write-Header "Summary  $Tag ($scope)"
$ok = $true
foreach ($check in @(
        @("Checksums        (SHA256SUMS)", $checksumsOk),
        @("Build provenance (gh attestation verify)", $attestOk),
        @("Signatures       (cosign verify-blob)", $cosignOk),
        @("SBOM             (CycloneDX)", $sbomOk))) {
    if ($check[1]) { Write-Pass $check[0] } else { Write-Fail $check[0]; $ok = $false }
}
Write-Host ""
if ($ok) {
    Write-Host "  Release $Tag passed every check." -ForegroundColor Green
    exit 0
}
Write-Host "  One or more checks failed; see above." -ForegroundColor Red
exit 1
