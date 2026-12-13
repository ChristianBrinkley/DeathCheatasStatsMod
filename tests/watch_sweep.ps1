<#
Follows the game log during a relic sweep and shows only the sweep's lines and errors.
Run it while a sweep runs:  powershell -NoProfile -File tests/watch_sweep.ps1
Press Ctrl+C to stop watching (the sweep keeps running).
#>
$log = Join-Path $env:APPDATA "SlayTheSpire2\logs\godot.log"
Write-Host "Watching $log (Ctrl+C to stop)" -ForegroundColor Cyan
while (-not (Test-Path $log)) { Start-Sleep -Seconds 1 }

Get-Content $log -Tail 200 -Wait | ForEach-Object {
    if ($_ -match '\[Sweep\] (.*)') {
        $text = $Matches[1]
        $color = if ($text -match '^\s+failed|Stopping') { 'Red' }
                 elseif ($text -match '^\[\d+/\d+\]') { 'White' }
                 elseif ($text -match '^Done') { 'Green' }
                 else { 'DarkGray' }
        Write-Host ("{0:HH:mm:ss}  {1}" -f (Get-Date), $text) -ForegroundColor $color
    }
    elseif ($_ -match '^\[ERROR\]|Exception') {
        Write-Host ("{0:HH:mm:ss}  {1}" -f (Get-Date), $_) -ForegroundColor Yellow
    }
}
