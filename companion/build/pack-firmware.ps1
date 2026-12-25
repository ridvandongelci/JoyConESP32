<#
.SYNOPSIS
    Builds the ESPCon firmware (optional) and packs it into a signed .jcfw package.

.DESCRIPTION
    1. With -Build: loads the ESP-IDF PowerShell profile and runs 'idf.py build' in the repo root.
    2. Runs 'SignTool pack' on the ESP-IDF build folder, signing with the production key by default.
    3. Runs 'SignTool verify' on the result against companion/keys/trusted.

    The package version comes from the app image (PROJECT_VER), unless -Version is given.
    See companion/docs/RELEASING.md.

.EXAMPLE
    ./companion/build/pack-firmware.ps1
    Packs the existing build/ folder with the production key into companion/artifacts/firmware/.

.EXAMPLE
    ./companion/build/pack-firmware.ps1 -Build -Notes release-notes.md

.EXAMPLE
    ./companion/build/pack-firmware.ps1 -Key D:\secure\release\private.pem -OutDir D:\release
#>
[CmdletBinding()]
param(
    # Run 'idf.py build' first.
    [switch] $Build,

    # ESP-IDF PowerShell profile that puts idf.py on PATH.
    [string] $IdfProfile = 'C:\Espressif\tools\Microsoft.v5.5.7.PowerShell_profile.ps1',

    # ESP-IDF build folder. Default: <repo>\build.
    [string] $BuildDir,

    # Private signing key (PKCS#8 PEM). Default: the production key,
    # %USERPROFILE%\ESPCon-keys\firmware-release2026\private.pem. The app trusts only keys in companion\keys\trusted.
    [string] $Key,

    # Output folder. Default: companion\artifacts\firmware.
    [string] $OutDir,

    # Package version override (must match PROJECT_VER unless -AllowVersionMismatch).
    [string] $Version,

    # Markdown release notes file.
    [string] $Notes,

    # Oldest companion app version that may install this firmware.
    [string] $MinAppVersion = '1.0.0',

    # Companion protocol version the firmware speaks.
    [int] $Protocol = 1,

    # Pack even if -Version differs from the version embedded in the app image (test packages only).
    [switch] $AllowVersionMismatch,

    # Build configuration for the SignTool.
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$companion = Split-Path -Parent $PSScriptRoot
$repo = Split-Path -Parent $companion
if (-not $BuildDir) { $BuildDir = Join-Path $repo 'build' }
if (-not $Key) { $Key = Join-Path $env:USERPROFILE 'ESPCon-keys\firmware-release2026\private.pem' }
if (-not $OutDir) { $OutDir = Join-Path $companion 'artifacts\firmware' }

# dotnet may be installed per user without being on PATH.
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    $userDotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet'
    if (Test-Path (Join-Path $userDotnet 'dotnet.exe')) {
        $env:PATH = "$userDotnet;$env:PATH"
        $env:DOTNET_ROOT = $userDotnet
    } else {
        throw 'The .NET SDK (dotnet) was not found. Install the .NET 10 SDK.'
    }
}
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

if ($Build) {
    if (-not (Test-Path $IdfProfile)) {
        throw "ESP-IDF profile not found: $IdfProfile (pass -IdfProfile)."
    }
    Write-Host "==> Building firmware with ESP-IDF ($IdfProfile)" -ForegroundColor Cyan
    Push-Location $repo
    try {
        . $IdfProfile
        idf.py build
        if ($LASTEXITCODE -ne 0) { throw "idf.py build failed (exit $LASTEXITCODE)." }
    } finally {
        Pop-Location
    }
}

if (-not (Test-Path (Join-Path $BuildDir 'flasher_args.json'))) {
    throw "No ESP-IDF build in $BuildDir. Run with -Build, or build the firmware first."
}
if (-not (Test-Path $Key)) {
    throw "Signing key not found: $Key. Pass -Key with the production firmware key (keys/README.md)."
}

$signToolProject = Join-Path $companion 'tools\JoyConEsp.SignTool\JoyConEsp.SignTool.csproj'
Write-Host '==> Building SignTool' -ForegroundColor Cyan
dotnet build $signToolProject -c $Configuration --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw "SignTool build failed (exit $LASTEXITCODE)." }
$signTool = Join-Path $companion "tools\JoyConEsp.SignTool\bin\$Configuration\net10.0-windows\JoyConEsp.SignTool.dll"

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$packArgs = @('pack', '--build', $BuildDir, '--key', $Key, '--out', ($OutDir.TrimEnd('\', '/') + '\'),
              '--min-app', $MinAppVersion, '--protocol', $Protocol)
if ($Version) { $packArgs += @('--version', $Version) }
if ($Notes) { $packArgs += @('--notes', $Notes) }
if ($AllowVersionMismatch) { $packArgs += '--allow-version-mismatch' }

Write-Host '==> Packing' -ForegroundColor Cyan
$output = & dotnet $signTool @packArgs
$code = $LASTEXITCODE
$output | ForEach-Object { Write-Host $_ }
if ($code -ne 0) { throw "SignTool pack failed (exit $code)." }

$package = ($output | Select-String -Pattern '^Packed (.+)$' | Select-Object -First 1).Matches[0].Groups[1].Value
Write-Host '==> Verifying' -ForegroundColor Cyan
& dotnet $signTool verify $package --trusted (Join-Path $companion 'keys\trusted')
if ($LASTEXITCODE -ne 0) { throw "Verification failed (exit $LASTEXITCODE). Is the signing key's public half in companion\keys\trusted?" }

Write-Host "==> Done: $package" -ForegroundColor Green
