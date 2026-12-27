<#
.SYNOPSIS
  Runs one of the mod's scenarios on The Minish Cap (USA) in the native host, on disposable user data.

.DESCRIPTION
  The mod is built against the runtime and its mod API only.

  1. Takes the player's active Minish Cap installation (installations\active.json -> revisions\<id>): its prepared
     MinishCap.GameFunctions.dll, checked against the installation's SHA-256, and its profile.json. Checks the ROM's SHA-1
     against the profile. Neither is copied or written.
  2. Builds the mod (Release; with -p:FaultTests=true for the fault scenarios) and the scenario drivers, unless -NoBuild.
  3. Makes a run folder under -StagingRoot\<timestamp>-<scenario> with a fresh, empty user-data folder and a profile
     folder holding only the profile (no state layout, so the host runs the scenario at the end of each video frame).
     Installs the mod package zip into user-data\mods.
  4. Runs ADMG101.NativeHost with --scenario, ADMG101_RUNTIME_PROOF_FAULT set for the fault scenarios, and waits.
  5. Copies result.json, screenshots and the host log into the run folder and checks, after the process has ended:
       Framework, ProviderFault: exit code 0, scenario Passed, the mod's state file written with state "complete".
       HookFault: exit code 1, scenario Passed, the host log names runtime-proof and TitleTask, the mod's state file never
       holds its partial state, and nothing of the mod ran after its HookFault line (no SaveWritten, StateWritten, Quitting
       or Frame line; only the runtime's own record of the fault).
     Then that the prepared DLL and the ROM are unchanged, deletes the ROM copy the host stores in user-data, and writes
     run-summary.json.

.PARAMETER Scenario
  Framework (release build), ProviderFault or HookFault (test build).

.EXAMPLE
  .\tools\Invoke-RuntimeModProof.ps1 -Scenario Framework -Rom <your ROM> -AdmgRoot <ADMG-101 checkout>
  .\tools\Invoke-RuntimeModProof.ps1 -Scenario ProviderFault -Rom <your ROM> -AdmgRoot <ADMG-101 checkout>
  .\tools\Invoke-RuntimeModProof.ps1 -Scenario HookFault -Rom <your ROM> -AdmgRoot <ADMG-101 checkout>
#>
#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidateSet('Framework', 'ProviderFault', 'HookFault')] [string] $Scenario,
    [Parameter(Mandatory)] [string] $Rom,   # your own The Legend of Zelda: The Minish Cap (USA) ROM
    [string] $AdmgRoot = $(if ($env:AdmgPlatformRoot) { $env:AdmgPlatformRoot } else { Join-Path $PSScriptRoot '..\admg-101' }),
    [string] $HostExe,
    [string] $InstallationsRoot = (Join-Path $env:LOCALAPPDATA 'ADMG101\installations'),
    [string] $CatalogGameId = 'zelda-minish-cap',
    [string] $StagingRoot = (Join-Path $PSScriptRoot '..\logs\runs'),
    [int] $TimeoutMinutes = 5,
    [switch] $NoBuild
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$admg = (Resolve-Path -LiteralPath $AdmgRoot).Path
if (-not $HostExe) { $HostExe = Join-Path $admg 'src\ADMG101.NativeHost\bin\Release\net10.0\ADMG101.NativeHost.exe' }
$modDir = Split-Path -Parent $PSScriptRoot
$fault = @{ Framework = $null; ProviderFault = 'provider'; HookFault = 'hook' }[$Scenario]
$driverType = "RuntimeProof.Verification.$($Scenario)Scenario"

function Get-Sha256([string] $Path) { (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant() }
function Get-Sha1([string] $Path) { (Get-FileHash -Algorithm SHA1 -LiteralPath $Path).Hash.ToLowerInvariant() }

# 1. The installed game
$active = Get-Content -Raw (Join-Path $InstallationsRoot 'active.json') | ConvertFrom-Json
$installationId = $active.Games.$CatalogGameId.InstallationId
if (-not $installationId) { throw "No active installation of $CatalogGameId in $InstallationsRoot\active.json." }
$revision = Join-Path $InstallationsRoot "revisions\$installationId"
$installation = Get-Content -Raw (Join-Path $revision 'installation.json') | ConvertFrom-Json
$assembly = Join-Path $revision $installation.AssemblyFile
$profilePath = Join-Path $revision $installation.ProfileFile
$expected = ($installation.Files | Where-Object Path -eq $installation.AssemblyFile).Sha256
$assemblySha = Get-Sha256 $assembly
if ($assemblySha -ne $expected) { throw "$assembly has SHA-256 $assemblySha; its installation says $expected." }
$gameProfile = Get-Content -Raw $profilePath | ConvertFrom-Json
if (-not (Test-Path -LiteralPath $Rom)) { throw "The ROM $Rom is missing." }
$romSha1 = Get-Sha1 $Rom
if ($romSha1 -ne $gameProfile.romSha1) { throw "$Rom has SHA-1 $romSha1; the profile needs $($gameProfile.romSha1)." }
if (-not (Test-Path -LiteralPath $HostExe)) { throw "The native host $HostExe is missing: build ADMG101.NativeHost (Release) first." }

# 2. The mod and the drivers
$faultBuild = [bool]$fault
if (-not $NoBuild) {
    $buildArgs = @('build', (Join-Path $modDir 'RuntimeProof.csproj'), '-c', 'Release', '-nologo', '-v:q', "-p:AdmgPlatformRoot=$admg/")
    if ($faultBuild) { $buildArgs += '-p:FaultTests=true' }
    & dotnet @buildArgs
    if ($LASTEXITCODE -ne 0) { throw 'The mod did not build.' }
    & dotnet build (Join-Path $modDir 'verification\RuntimeProof.Verification.csproj') -c Release -nologo -v:q "-p:AdmgPlatformRoot=$admg/"
    if ($LASTEXITCODE -ne 0) { throw 'The scenario drivers did not build.' }
}
$package = Join-Path $modDir ($(if ($faultBuild) { 'bin\fault' } else { 'bin' }) + '\Release\net10.0\package\runtime-proof-1.0.1.zip')
$driver = Join-Path $modDir 'verification\bin\Release\net10.0\RuntimeProof.Verification.dll'
foreach ($required in @($package, $driver)) { if (-not (Test-Path -LiteralPath $required)) { throw "Missing $required." } }

# 3. Disposable run folder
$run = New-Item -ItemType Directory -Force (Join-Path $StagingRoot ("{0:yyyyMMdd-HHmmss}-{1}" -f (Get-Date), $Scenario))
$userData = New-Item -ItemType Directory -Force (Join-Path $run 'user-data')
$profiles = New-Item -ItemType Directory -Force (Join-Path $run 'profiles')
Copy-Item -LiteralPath $profilePath (Join-Path $profiles "$($gameProfile.gameId).json")
$mods = New-Item -ItemType Directory -Force (Join-Path $userData 'mods')
Copy-Item -LiteralPath $package $mods
$packageSha = Get-Sha256 $package

# 4. The host
$stdout = Join-Path $run 'host-stdout.txt'
$stderr = Join-Path $run 'host-stderr.txt'
$hostArgs = @('--game', $gameProfile.gameId, '--profile-dir', $profiles.FullName, '--game-assembly', $assembly, '--rom', $Rom,
    '--user-data', $userData.FullName, '--mute', '--windowed', '--scenario', "$driver::$driverType")
$env:ADMG101_RUNTIME_PROOF_FAULT = $fault
try {
    $process = Start-Process -FilePath $HostExe -ArgumentList ($hostArgs | ForEach-Object { '"' + $_ + '"' }) -PassThru -NoNewWindow `
        -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    if (-not $process.WaitForExit($TimeoutMinutes * 60 * 1000)) {
        $process.Kill($true)
        throw "The host did not finish within $TimeoutMinutes minutes."
    }
    $exitCode = $process.ExitCode
}
finally {
    Remove-Item Env:ADMG101_RUNTIME_PROOF_FAULT -ErrorAction SilentlyContinue
}

# 5. Evidence and checks after exit
$output = Get-ChildItem -Directory (Join-Path $userData 'scenarios') | Sort-Object Name | Select-Object -Last 1
if (-not $output) { throw "The scenario wrote no output folder (exit code $exitCode); see $stdout." }
Copy-Item -Path (Join-Path $output.FullName '*') -Destination $run
$result = Get-Content -Raw (Join-Path $run 'result.json') | ConvertFrom-Json
$hostLog = Get-ChildItem (Join-Path $userData 'logs') -Filter 'host-*.log' | Sort-Object LastWriteTime | Select-Object -Last 1
Copy-Item -LiteralPath $hostLog.FullName (Join-Path $run 'host.log')
$log = Get-Content -LiteralPath $hostLog.FullName
$statePath = Join-Path $userData "saves\$($gameProfile.gameId).sav.runtime-proof.json"

$checks = [ordered]@{}
$checks['scenario passed'] = $result.outcome -eq 'Passed'
if ($Scenario -eq 'HookFault') {
    $checks['exit code 1 (the game stopped)'] = $exitCode -eq 1
    $checks['host log names the mod and function'] = [bool]($log | Select-String -SimpleMatch 'The mod runtime-proof failed in TitleTask')
    # The game writes its save once at boot, so the mod may have written its state then; never the partial state after.
    $state = if (Test-Path -LiteralPath $statePath) { Get-Content -Raw $statePath | ConvertFrom-Json } else { $null }
    $checks['mod state never written partially'] = $null -eq $state -or $state.state -eq 'complete'
    $faultLine = ($log | Select-String -SimpleMatch '[mod runtime-proof] HookFault' | Select-Object -First 1).LineNumber
    # After it, the only line under the mod's name is the runtime's own record of the fault ("Failed in TitleTask ...").
    $after = @($log | Select-Object -Skip $faultLine | Where-Object { $_ -like '*`[mod runtime-proof`]*' -and $_ -notlike '*`[mod runtime-proof`] Failed in TitleTask while the game ran*' })
    $checks['no code of the mod ran after its fault (no SaveWritten, StateWritten, Quitting, Frame)'] = $faultLine -gt 0 -and $after.Count -eq 0
}
else {
    $checks['exit code 0'] = $exitCode -eq 0
    $state = if (Test-Path -LiteralPath $statePath) { Get-Content -Raw $statePath | ConvertFrom-Json } else { $null }
    $checks['mod state file written on quit, state complete'] = $null -ne $state -and $state.state -eq 'complete'
}
$checks['prepared DLL unchanged'] = (Get-Sha256 $assembly) -eq $assemblySha
$checks['ROM unchanged'] = (Get-Sha1 $Rom) -eq $romSha1

# The host keeps a copy of the ROM in user data; it is not evidence and is not kept.
Get-ChildItem -LiteralPath $userData -Filter '*.gba' -File | Remove-Item -Force

$summary = [ordered]@{
    scenario = $Scenario
    driver = $driverType
    time = (Get-Date).ToString('o')
    exitCode = $exitCode
    outcome = $result.outcome
    summary = $result.summary
    checks = $checks
    passed = -not ($checks.Values -contains $false)
    package = @{ path = $package; sha256 = $packageSha; faultTests = $faultBuild }
    game = @{ installation = $installationId; assembly = $assembly; sha256 = $assemblySha; profile = $profilePath }
    rom = @{ path = $Rom; sha1 = $romSha1 }
    host = @{ path = $HostExe; sha256 = (Get-Sha256 $HostExe) }
    arguments = $hostArgs
    screenshots = @(Get-ChildItem -LiteralPath $run -Filter '*.png' | ForEach-Object FullName)
}
$summary | ConvertTo-Json -Depth 5 | Set-Content -Encoding utf8 (Join-Path $run 'run-summary.json')
foreach ($check in $checks.GetEnumerator()) { Write-Host ("{0} {1}" -f ($(if ($check.Value) { 'PASS' } else { 'FAIL' }), $check.Key)) }
Write-Host "$Scenario $(if ($summary.passed) { 'PASSED' } else { 'FAILED' }): $($result.summary) ($run)"
if (-not $summary.passed) { exit 1 }
