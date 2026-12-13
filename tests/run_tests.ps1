<#
Runs the scenario tests in tests/scenarios against the real game.

  1. Publishes the mod and builds the test harness mod.
  2. Copies the harness into the game's mods folder (it is removed again at the end).
  3. Starts the game once per scenario with --scenario, waits for it to quit, and reports the result.

The game must be closed first. Usage:
  powershell -ExecutionPolicy Bypass -File tests/run_tests.ps1 [-Scenario silver_crucible] [-NoBuild]
#>
param(
    [string]$Scenario = "*",
    [switch]$NoBuild,
    [string]$Seed = "1",
    [ValidateSet("Normal", "Fast", "Instant")][string]$FastMode = "Instant"
)

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
$harnessProject = Join-Path $PSScriptRoot "TestHarness/DeathCheatasStatsModTests.csproj"
$logDir = Join-Path $PSScriptRoot "logs"

if (Get-Process -Name SlayTheSpire2 -ErrorAction SilentlyContinue) {
    throw "Close Slay the Spire 2 first: it locks the mod files."
}

$sts2Path = (& dotnet msbuild $harnessProject -getProperty:Sts2Path).Trim()
$exe = Join-Path $sts2Path "SlayTheSpire2.exe"
$harnessDir = Join-Path $sts2Path "mods/DeathCheatasStatsModTests"

if (-not $NoBuild) {
    Write-Host "Publishing the mod..."
    & dotnet publish (Join-Path $repo "DeathCheatasStatsMod.csproj") -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed." }
    Write-Host "Building the test harness..."
    & dotnet build $harnessProject -c Release -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "Building the test harness failed." }
}

$harnessOut = Join-Path $PSScriptRoot "TestHarness/bin/Release/net9.0"
New-Item -ItemType Directory -Force $harnessDir | Out-Null
Copy-Item (Join-Path $harnessOut "DeathCheatasStatsModTests.dll"), (Join-Path $harnessOut "DeathCheatasStatsModTests.json") $harnessDir -Force
New-Item -ItemType Directory -Force $logDir | Out-Null

$results = @()
try {
    foreach ($file in Get-ChildItem (Join-Path $PSScriptRoot "scenarios") -Filter "$Scenario.txt") {
        $log = Join-Path $logDir "$($file.BaseName).log"
        Remove-Item $log -ErrorAction SilentlyContinue
        Write-Host "Running $($file.BaseName)..."
        $gameArgs = @("--scenario=`"$($file.FullName)`"", "--seed=$Seed", "--fast-mode=$FastMode", "--log-file=`"$log`"")
        $proc = Start-Process -FilePath $exe -ArgumentList $gameArgs -WorkingDirectory $sts2Path -PassThru
        $null = $proc.Handle # keeps the exit code readable after the process ends
        if (-not $proc.WaitForExit(15 * 60 * 1000)) {
            Stop-Process -Id $proc.Id -Force
            $results += [pscustomobject]@{ Scenario = $file.BaseName; Result = "TIMED OUT"; ExitCode = $null }
            continue
        }
        $code = $proc.ExitCode
        $results += [pscustomobject]@{ Scenario = $file.BaseName; Result = $(if ($code -eq 0) { "PASS" } else { "FAIL" }); ExitCode = $code }
        if (Test-Path $log) {
            Get-Content $log | Select-String -Pattern "PASS |FAIL |failed|Scenario|Line \d+: cardreward check" | ForEach-Object { Write-Host "  $_" }
        }
    }
}
finally {
    Remove-Item -Recurse -Force $harnessDir -ErrorAction SilentlyContinue
}

$results | Format-Table -AutoSize
if ($results.Count -eq 0) { throw "No scenarios matched '$Scenario'." }
if ($results | Where-Object { $_.Result -ne "PASS" }) { exit 1 }
