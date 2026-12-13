<#
Runs the scenario tests in tests/scenarios against the real game.

  1. Publishes the mod and builds the test harness mod.
  2. Copies the harness into the game's mods folder (it is removed again at the end).
  3. Starts the game once per scenario with --scenario, waits for it to quit, and reports the result.

With -Sweep, runs the combat relic sweep instead (one game launch, about 10-15 s per relic):
  - writes tests/logs/relics.snapshot.txt and tests/logs/relics.coverage.txt,
  - compares the snapshot with tests/snapshots/relics.txt and fails on any difference,
  - -UpdateSnapshot accepts the new snapshot (review the diff first),
  - -Relics ID,ID sweeps only those relics (no snapshot comparison).
  - writes tests/logs/relics.report.html (tooltip lines per relic, search, filters, changes since the
    committed snapshot) and opens it; -NoReport skips opening it.
  - -Report alone rebuilds and opens the report from the last sweep, without running the game.

The game must be closed first. Usage:
  powershell -ExecutionPolicy Bypass -File tests/run_tests.ps1 [-Scenario silver_crucible] [-NoBuild]
  powershell -ExecutionPolicy Bypass -File tests/run_tests.ps1 -Sweep [-Relics ANCHOR,PEN_NIB] [-UpdateSnapshot]
Add -Headless to run the game without a window.
#>
param(
    [string]$Scenario = "*",
    [switch]$Sweep,
    [string]$Relics = "",
    [switch]$UpdateSnapshot,
    [switch]$NoBuild,
    [switch]$Headless,
    [double]$TimeScale = 10,
    [switch]$NoReport,
    [switch]$Report,
    [string]$Seed = "1",
    [ValidateSet("Normal", "Fast", "Instant")][string]$FastMode = "Instant"
)

$ErrorActionPreference = "Stop"

# Fills tests/report_template.html with a sweep's results and the committed snapshot, then opens it.
function Write-Report([string]$resultsFile, [string]$snapshotFile, [string]$reportFile) {
    $baseline = "null"
    if (Test-Path $snapshotFile) {
        $map = [ordered]@{}
        foreach ($line in Get-Content $snapshotFile) {
            if ($line -match '^([^#\t][^\t]*)\t(.*)$') { $map[$Matches[1]] = $Matches[2] }
        }
        $baseline = $map | ConvertTo-Json -Compress
    }
    $data = (Get-Content $resultsFile -Raw -Encoding UTF8).Replace("</", "<\/")
    $html = (Get-Content (Join-Path $PSScriptRoot "report_template.html") -Raw -Encoding UTF8).
        Replace("/*SWEEP_DATA*/null", $data).Replace("/*BASELINE*/null", $baseline.Replace("</", "<\/"))
    [IO.File]::WriteAllText($reportFile, $html, [Text.UTF8Encoding]::new($false))
    Write-Host "Report: $reportFile"
    if (-not $NoReport) { Start-Process $reportFile }
}

if ($Report) {
    $last = Join-Path $PSScriptRoot "logs/relics.results.json"
    if (-not (Test-Path $last)) { throw "No sweep results yet: run with -Sweep first." }
    Write-Report $last (Join-Path $PSScriptRoot "snapshots/relics.txt") (Join-Path $PSScriptRoot "logs/relics.report.html")
    exit 0
}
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

function Start-Game([string[]]$gameArgs, [int]$timeoutMinutes) {
    if ($Headless) { $gameArgs = @("--headless") + $gameArgs } # Godot's no-window mode
    $proc = Start-Process -FilePath $exe -ArgumentList $gameArgs -WorkingDirectory $sts2Path -PassThru
    $null = $proc.Handle # keeps the exit code readable after the process ends
    if (-not $proc.WaitForExit($timeoutMinutes * 60 * 1000)) {
        Stop-Process -Id $proc.Id -Force
        return $null
    }
    return $proc.ExitCode
}

if ($Sweep) {
    $newSnapshot = Join-Path $logDir "relics.snapshot.txt"
    $coverage = Join-Path $logDir "relics.coverage.txt"
    $committed = Join-Path $PSScriptRoot "snapshots/relics.txt"
    $results = Join-Path $logDir "relics.results.json"
    $reportPath = Join-Path $logDir "relics.report.html"
    Remove-Item $newSnapshot, $coverage, $results -ErrorAction SilentlyContinue
    $gameArgs = @("--relicsweep", "--seed=$Seed", "--timescale=$TimeScale", "--snapshot=`"$newSnapshot`"",
        "--coverage=`"$coverage`"", "--results=`"$results`"")
    if ($Relics) { $gameArgs += "--relics=$Relics" }
    Write-Host "Running the relic sweep (watch progress in the game log: [Sweep] lines)..."
    try { $code = Start-Game $gameArgs 120 } # the full sweep takes about 45 minutes
    finally { Remove-Item -Recurse -Force $harnessDir -ErrorAction SilentlyContinue }

    if ($null -eq $code) { throw "The sweep timed out." }
    if (-not (Test-Path $newSnapshot)) { throw "The sweep wrote no snapshot (exit code $code). See the game log." }
    Get-Content $coverage | Write-Host
    $failed = $code -ne 0
    if ($failed) { Write-Host "The sweep reported failed relics or mod errors (exit code $code)." -ForegroundColor Red }

    # Compares with the committed snapshot as it was before this run (-UpdateSnapshot replaces it below).
    if (Test-Path $results) { Write-Report $results $committed $reportPath }

    if ($Relics) {
        Write-Host "Partial sweep: not compared with the committed snapshot."
        Get-Content $newSnapshot | Write-Host
    }
    elseif ($UpdateSnapshot -or -not (Test-Path $committed)) {
        New-Item -ItemType Directory -Force (Split-Path $committed) | Out-Null
        Copy-Item $newSnapshot $committed -Force
        Write-Host "Snapshot saved to tests/snapshots/relics.txt. Review it, then commit it."
    }
    else {
        $diff = Compare-Object (Get-Content $committed) (Get-Content $newSnapshot)
        if ($diff) {
            Write-Host "The snapshot changed (<= committed, => new):" -ForegroundColor Red
            $diff | ForEach-Object { Write-Host "  $($_.SideIndicator) $($_.InputObject)" }
            Write-Host "If the changes are intended, rerun with -UpdateSnapshot."
            $failed = $true
        }
        else { Write-Host "Snapshot matches tests/snapshots/relics.txt." -ForegroundColor Green }
    }
    if ($failed) { exit 1 }
    exit 0
}

$results = @()
try {
    foreach ($file in Get-ChildItem (Join-Path $PSScriptRoot "scenarios") -Filter "$Scenario.txt") {
        $log = Join-Path $logDir "$($file.BaseName).log"
        Remove-Item $log -ErrorAction SilentlyContinue
        Write-Host "Running $($file.BaseName)..."
        $gameArgs = @("--scenario=`"$($file.FullName)`"", "--seed=$Seed", "--fast-mode=$FastMode", "--log-file=`"$log`"")
        $code = Start-Game $gameArgs 15
        if ($null -eq $code) {
            $results += [pscustomobject]@{ Scenario = $file.BaseName; Result = "TIMED OUT"; ExitCode = $null }
            continue
        }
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
