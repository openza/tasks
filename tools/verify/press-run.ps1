param([Parameter(Mandatory)][string]$Work)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'CI runners only.' }
$family = 'Openza.OpenzaTasks_q7pgk2crrc53t'
$trace = 'C:\Users\Public\openza-trace.txt'
$press = 'C:\Users\Public\press.ps1'
Copy-Item "$PSScriptRoot\press.ps1" $press
function Get-App { @(Get-Process Openza.Tasks.Desktop -ErrorAction SilentlyContinue) }
function Stop-App { Get-App | Stop-Process -Force; Start-Sleep 3 }
function Add-Reminder($title) {
    $at = (Get-Date).ToUniversalTime().AddDays(2)
    $id = ((& openza task add $title --reminder $at.ToString('yyyy-MM-ddTHH:mm:ssZ') -f json | Out-String) | ConvertFrom-Json).data.id
    $seconds = [int64][Math]::Floor(($at - [DateTime]'1970-01-01Z').ToUniversalTime().TotalSeconds)
    if (-not $seconds) { $seconds = [DateTimeOffset]::new($at).ToUnixTimeSeconds() }
    @{ Id = $id; At = [DateTimeOffset]::new($at).ToUnixTimeSeconds() }
}
function Get-Task($id) { ((& openza task list -f json | Out-String) | ConvertFrom-Json).data | Where-Object id -eq $id | ConvertTo-Json -Compress }
function Test-Press([string]$label, [string]$level, [string]$kind, [bool]$running) {
    $task = Add-Reminder "$label"
    Stop-App
    if ($running) { Start-Process "shell:AppsFolder\$family!App"; Start-Sleep 25 }
    Set-Content $trace ''
    $before = Get-Task $task.Id
    $since = Get-Date
    $out = "C:\Users\Public\press-out.txt"; Remove-Item $out -ErrorAction SilentlyContinue
    $argument = "action=$kind;at=$($task.At);task=$($task.Id)"
    $command = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File $press -Arguments '$argument' -Snooze 1h -Out $out"
    if ($level -eq 'normal') { & runas.exe /trustlevel:0x20000 $command | Out-Null }
    else { Start-Process powershell.exe -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File $press -Arguments `"$argument`" -Snooze 1h -Out $out" }
    Start-Sleep 45
    Write-Host "RESULT $label sender: $(Get-Content $out -ErrorAction SilentlyContinue)"
    Write-Host "RESULT $label processes: $((Get-App | ForEach-Object { "window=$($_.MainWindowHandle)" }) -join ' ')"
    Get-Content $trace | Where-Object { $_ } | ForEach-Object { Write-Host "RESULT $label trace: $_" }
    Write-Host "RESULT $label task before: $before"
    Write-Host "RESULT $label task after:  $(Get-Task $task.Id)"
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = $since; Id = 1000, 1026 } -ErrorAction SilentlyContinue |
        ForEach-Object { $m = $_.Message -replace '\s+', ' '; Write-Host "RESULT $label event: $($m.Substring(0, [Math]::Min(300, $m.Length)))" }
    Stop-App
}
foreach ($name in 'before', 'after') {
    Get-AppxPackage Openza.OpenzaTasks | Remove-AppxPackage
    Add-AppxPackage -Path "$Work\$name.msix"
    Start-Process "shell:AppsFolder\$family!App"; Start-Sleep 25; Stop-App
    foreach ($level in 'administrator', 'normal') {
        foreach ($kind in 'snooze', 'open') {
            Test-Press "$name-$level-$kind-closed" $level $kind $false
        }
        Test-Press "$name-$level-snooze-running" $level 'snooze' $true
    }
}
