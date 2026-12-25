<#
.SYNOPSIS
    Issues ESPCon Pro licence files for one or more boards.

.DESCRIPTION
    For each chip id (the one the customer sees on ESPCon's Licence page):
      1. 'SignTool licence issue' signs a licence with the licence private key.
      2. 'SignTool licence verify' checks it against companion/keys/licence-trusted for that board.
      3. A line is added to issued.csv in the output folder, so you have a record of every licence.

    The customer installs the .lic file with "Import file" on the Licence page.
    See companion/docs/LICENSING.md.

.EXAMPLE
    ./companion/build/issue-licence.ps1
    Asks for the chip id(s), then issues permanent licences with the production licence key.

.EXAMPLE
    ./companion/build/issue-licence.ps1 -Board 24:6F:28:AB:CD:EF -Id ORDER-1001 -Customer "Sam (Etsy)"

.EXAMPLE
    ./companion/build/issue-licence.ps1 -Board 246F28ABCDEF,246F28ABCD00 -Id ORDER-1002 -Expires 2027-12-31
    Two boards for one order: licence ids ORDER-1002-1 and ORDER-1002-2.

.EXAMPLE
    ./companion/build/issue-licence.ps1 -Board 02:4A:43:45:53:4E -Dev
    A test licence signed with the development licence key (only dev builds accept it).
#>
[CmdletBinding()]
param(
    # Chip id(s) from the customer's Licence page, such as 24:6F:28:AB:CD:EF. Asked for if omitted.
    [string[]] $Board,

    # Licence id, for example your order number. With several boards, -1, -2, ... is appended.
    # Default: a new id per licence.
    [string] $Id,

    # Last valid day (yyyy-mm-dd, UTC). Default: never expires.
    [string] $Expires,

    # Who it is for. Written only to issued.csv, not into the licence.
    [string] $Customer = '',

    # Licence private key. Default: the production licence key in %USERPROFILE%\ESPCon-keys.
    [string] $Key,

    # Sign with the development licence key (companion\keys\licence-dev) for testing.
    [switch] $Dev,

    # Output folder. Default: %USERPROFILE%\ESPCon-licences (\dev with -Dev).
    [string] $OutDir,

    # Overwrite an existing licence file for the same board.
    [switch] $Force,

    # Open the output folder when done.
    [switch] $Open
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$companion = Split-Path -Parent $PSScriptRoot

if (-not $Key) {
    $Key = if ($Dev) { Join-Path $companion 'keys\licence-dev\private.pem' }
           else { Join-Path $env:USERPROFILE 'ESPCon-keys\licence-release2026\private.pem' }
}
if (-not $OutDir) {
    $OutDir = Join-Path $env:USERPROFILE 'ESPCon-licences'
    if ($Dev) { $OutDir = Join-Path $OutDir 'dev' }
}
if (-not (Test-Path $Key)) {
    throw "Licence private key not found: $Key (pass -Key, or -Dev for the development key)."
}

if (-not $Board -or $Board.Count -eq 0) {
    $answer = Read-Host "Chip id(s) from the customer's Licence page (separate several with spaces or commas)"
    $Board = @($answer)
}
# Accept "a,b" and "a b" as well as separate arguments.
$boards = @($Board | ForEach-Object { $_ -split '[\s,;]+' } | Where-Object { $_ } | Select-Object -Unique)
if ($boards.Count -eq 0) { throw 'No chip id given.' }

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

$signToolProject = Join-Path $companion 'tools\JoyConEsp.SignTool\JoyConEsp.SignTool.csproj'
Write-Host '==> Building SignTool' -ForegroundColor Cyan
dotnet build $signToolProject -c Release --nologo -v quiet | Out-Null
if ($LASTEXITCODE -ne 0) { throw "SignTool build failed (exit $LASTEXITCODE). Run 'dotnet build $signToolProject -c Release' to see why." }
$signTool = Join-Path $companion 'tools\JoyConEsp.SignTool\bin\Release\net10.0-windows\JoyConEsp.SignTool.dll'
$trusted = Join-Path $companion 'keys\licence-trusted'

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$log = Join-Path $OutDir 'issued.csv'

# Runs SignTool and returns its output lines (stdout and stderr). Windows PowerShell 5.1 turns a
# native program's stderr into errors, which 'Stop' would make fatal, so relax it for the call.
function Invoke-SignTool {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & dotnet $signTool @args 2>&1 | ForEach-Object { "$_" }
    } finally {
        $ErrorActionPreference = $previous
    }
}

$issued = @()
$failed = @()
$n = 0
foreach ($b in $boards) {
    $n++
    $fileName = ($b -replace '[^0-9A-Fa-f]', '').ToUpperInvariant() + '.lic'
    $outFile = Join-Path $OutDir $fileName

    $issueArgs = @('licence', 'issue', '--key', $Key, '--board', $b, '--out', $outFile)
    if ($Id) {
        $licenceId = if ($boards.Count -gt 1) { "$Id-$n" } else { $Id }
        $issueArgs += @('--id', $licenceId)
    }
    if ($Expires) { $issueArgs += @('--expires', $Expires) }
    if ($Force) { $issueArgs += '--force' }

    Write-Host "==> Board $b" -ForegroundColor Cyan
    $output = @(Invoke-SignTool @issueArgs)
    $code = $LASTEXITCODE
    $output | ForEach-Object { Write-Host "  $_" }
    if ($code -ne 0) { $failed += $b; continue }

    $m = $output | Select-String -Pattern '^Issued licence (\S+) \(\S+\) for board (\S+?)(,|$)' | Select-Object -First 1
    $licenceIdOut = $m.Matches[0].Groups[1].Value
    $boardOut = $m.Matches[0].Groups[2].Value
    $keyId = (($output | Select-String -Pattern 'signed by ([0-9a-f]{16})' | Select-Object -First 1).Matches[0].Groups[1].Value)

    $verify = @(Invoke-SignTool licence verify $outFile --board $boardOut --trusted $trusted)
    if ($LASTEXITCODE -ne 0) {
        $verify | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }
        Write-Host "  The licence was written but does not verify against $trusted. Is this key's public half there?" -ForegroundColor Red
        $failed += $b
        continue
    }
    Write-Host '  verified' -ForegroundColor Green

    $row = [pscustomobject]@{
        IssuedUtc = (Get-Date).ToUniversalTime().ToString('yyyy-MM-dd HH:mm:ss')
        Board     = $boardOut
        LicenceId = $licenceIdOut
        Expires   = if ($Expires) { $Expires } else { 'never' }
        KeyId     = $keyId
        Customer  = $Customer
        File      = $outFile
    }
    $row | Export-Csv -Path $log -Append -NoTypeInformation -Encoding UTF8
    $issued += $row
}

Write-Host ''
if ($issued.Count -gt 0) {
    Write-Host "==> Issued $($issued.Count) licence(s) into $OutDir" -ForegroundColor Green
    $issued | ForEach-Object { Write-Host "    $($_.File)" }
    Write-Host "    Record: $log"
    if ($Dev) { Write-Host '    Signed with the DEVELOPMENT key: only builds that still trust the dev licence key accept these.' -ForegroundColor Yellow }
    Write-Host '    Send the .lic file to the customer; they install it with "Import file" on the Licence page.'
}
if ($Open) { Invoke-Item $OutDir }
if ($failed.Count -gt 0) {
    throw "Failed for: $($failed -join ', ')"
}
