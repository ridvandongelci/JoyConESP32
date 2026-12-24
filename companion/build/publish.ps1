<#
.SYNOPSIS
    Builds the ESPCon installer and update packages (Velopack).

.DESCRIPTION
    1. Optionally builds and packs the firmware (pack-firmware.ps1), so the app bundles a .jcfw.
    2. Runs the tests (unless -SkipTests).
    3. Publishes the app self-contained for win-x64: users don't need .NET installed.
    4. Packs it with Velopack (vpk) into companion/artifacts/releases:
         ESPCon-Setup.exe                         installer (per-user, no admin rights)
         ESPCon-Portable.zip                      portable copy
         JoyConESP.Companion-<ver>-full.nupkg     update package (plus deltas when -PreviousReleases is given)
         releases.win.json, RELEASES              update index read by the app
    Upload everything in artifacts/releases to the GitHub release (the release workflow does this).

.EXAMPLE
    ./build/publish.ps1 -Version 1.1.0 -SkipFirmware
#>
[CmdletBinding()]
param(
    # App version (SemVer). Default: <Version> from Directory.Build.props.
    [string] $Version,

    # Don't build/pack firmware; bundle whatever .jcfw is in artifacts/firmware.
    [switch] $SkipFirmware,

    # Don't run the test suite.
    [switch] $SkipTests,

    # Folder with the previous release's packages, so vpk can make delta updates (optional).
    [string] $PreviousReleases,

    # Authenticode signing, passed to vpk --signParams (for example '/a /fd sha256 /tr http://timestamp.digicert.com /td sha256').
    # Leave empty for unsigned builds; Windows SmartScreen warns about unsigned installers.
    [string] $SignParams,

    [string] $Runtime = 'win-x64'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$companion = Split-Path -Parent $PSScriptRoot
$appProject = Join-Path $companion 'src\JoyConEsp.Companion.App\JoyConEsp.Companion.App.csproj'
$artifacts = Join-Path $companion 'artifacts'
$publishDir = Join-Path $artifacts "publish\$Runtime"
$releaseDir = Join-Path $artifacts 'releases'
$toolDir = Join-Path $artifacts 'tools'

function Invoke-Step([string] $name, [scriptblock] $body) {
    Write-Host "==> $name" -ForegroundColor Cyan
    & $body
    if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) { throw "$name failed (exit code $LASTEXITCODE)" }
}

if (-not $Version) {
    [xml] $props = Get-Content (Join-Path $companion 'Directory.Build.props')
    $Version = @($props.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ })[0]
}
$Version = $Version.TrimStart('v')
if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') { throw "Version '$Version' isn't SemVer (x.y.z or x.y.z-pre)." }
Write-Host "ESPCon $Version ($Runtime)"

if (-not $SkipFirmware) {
    Invoke-Step 'Build and pack firmware' { & (Join-Path $PSScriptRoot 'pack-firmware.ps1') -Build }
}

$firmware = @(Get-ChildItem (Join-Path $artifacts 'firmware') -Filter *.jcfw -ErrorAction SilentlyContinue)
if ($firmware.Count -eq 0) {
    Write-Warning 'No firmware package in artifacts/firmware: the app will have no bundled firmware and must download it.'
} elseif ($firmware.Count -gt 1) {
    Write-Warning ("Several firmware packages will be bundled ({0}); the app offers the newest." -f (($firmware | ForEach-Object Name) -join ', '))
}

if (-not $SkipTests) {
    Invoke-Step 'Run tests' { dotnet test (Join-Path $companion 'JoyConEsp.Companion.slnx') -c Release --nologo }
}

Invoke-Step 'Publish app' {
    if (Test-Path $publishDir) { Remove-Item -Recurse -Force $publishDir }
    dotnet publish $appProject -c Release -r $Runtime --self-contained true `
        -p:Version=$Version -p:PublishReadyToRun=true -p:DebugType=embedded -o $publishDir --nologo
}

# vpk must match the Velopack library version the app references.
[xml] $csproj = Get-Content $appProject
$velopackVersion = $csproj.SelectSingleNode('//PackageReference[@Include="Velopack"]').GetAttribute('Version')
$vpk = Join-Path $toolDir 'vpk.exe'
Invoke-Step "Install vpk $velopackVersion" {
    $installed = if (Test-Path $vpk) { (& dotnet tool list --tool-path $toolDir | Select-String '^vpk\s+(\S+)').Matches.Groups[1].Value } else { $null }
    if ($installed -ne $velopackVersion) {
        if ($installed) { dotnet tool uninstall vpk --tool-path $toolDir | Out-Null }
        dotnet tool install vpk --version $velopackVersion --tool-path $toolDir
    }
}

Invoke-Step 'Pack installer and update packages' {
    New-Item -ItemType Directory -Force $releaseDir | Out-Null
    $env:DOTNET_ROLL_FORWARD = 'Major' # vpk targets an older .NET; let it run on the installed SDK's runtime
    $vpkArgs = @(
        'pack',
        '--packId', 'JoyConESP.Companion',
        '--packVersion', $Version,
        '--packDir', $publishDir,
        '--mainExe', 'JoyConEsp.Companion.App.exe',
        '--packTitle', 'ESPCon',
        '--packAuthors', 'ESPCon',
        '--icon', (Join-Path $companion 'src\JoyConEsp.Companion.App\Assets\app.ico'),
        '--outputDir', $releaseDir,
        '--runtime', $Runtime
    )
    $notes = Join-Path $companion "release-notes\$Version.md"
    if (Test-Path $notes) { $vpkArgs += @('--releaseNotes', $notes) }
    # vpk makes delta packages by itself when the previous release's packages are in the output folder.
    if ($PreviousReleases) { Copy-Item (Join-Path $PreviousReleases '*') $releaseDir -Force }
    if ($SignParams) { $vpkArgs += @('--signParams', $SignParams) }
    & $vpk @vpkArgs
}

# Velopack names the installer and portable zip after the package id, which stays JoyConESP.Companion so
# existing installs keep updating. Give the two files people download the product name instead; updates
# only use the .nupkg files and releases.*.json, so this doesn't affect them.
Invoke-Step 'Name the installer and portable zip ESPCon' {
    $assets = Join-Path $releaseDir 'assets.win.json'
    $utf8 = New-Object System.Text.UTF8Encoding($false) # no BOM: vpk reads this file as JSON
    foreach ($pair in @(@('-Setup.exe', 'ESPCon-Setup.exe'), @('-Portable.zip', 'ESPCon-Portable.zip'))) {
        $built = Get-ChildItem $releaseDir -Filter "JoyConESP.Companion-*$($pair[0])" | Select-Object -First 1
        if ($built) {
            Move-Item $built.FullName (Join-Path $releaseDir $pair[1]) -Force
            if (Test-Path $assets) {
                $json = [IO.File]::ReadAllText($assets).Replace($built.Name, $pair[1])
                [IO.File]::WriteAllText($assets, $json, $utf8)
            }
        }
    }
}

Write-Host ''
Write-Host "Release files in $releaseDir" -ForegroundColor Green
Get-ChildItem $releaseDir | Sort-Object Name | ForEach-Object { '{0,-55} {1,10:N0} KB' -f $_.Name, ($_.Length / 1KB) }
