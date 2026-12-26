# Installs each variant on a disposable CI runner and times it. Runs in Windows PowerShell 5.1.
param([Parameter(Mandatory)][string]$Work)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'CI runners only: this installs and removes the Production package.' }
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Drawing
Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices;
public static class Cache {
  [DllImport("ntdll.dll")] static extern int RtlAdjustPrivilege(int p, bool e, bool t, out bool was);
  [DllImport("ntdll.dll")] static extern int NtSetSystemInformation(int c, ref int info, int len);
  public static int Purge() { bool was; RtlAdjustPrivilege(13, true, false, out was); int flush = 3; NtSetSystemInformation(80, ref flush, 4); int purge = 4; return NtSetSystemInformation(80, ref purge, 4); }
}
'@
$family = 'Openza.OpenzaTasks_q7pgk2crrc53t'
$localState = Join-Path $env:LOCALAPPDATA "Packages\$family\LocalState"
$cli = Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps\openza.exe'
$os = Get-CimInstance Win32_OperatingSystem; $cpu = Get-CimInstance Win32_Processor | Select-Object -First 1
Write-Host "RESULT machine $($os.Caption) $($os.Version), $($cpu.Name), $($cpu.NumberOfLogicalProcessors) logical processors, $([math]::Round($os.TotalVisibleMemorySize/1MB,1)) GB, screen $([Windows.Forms.Screen]::PrimaryScreen.Bounds.Width)x$([Windows.Forms.Screen]::PrimaryScreen.Bounds.Height)"
Write-Host "RESULT machine video $((Get-CimInstance Win32_VideoController | ForEach-Object Name) -join ', ')"

function Stop-App { Get-Process Openza.Tasks.Desktop, openza -ErrorAction SilentlyContinue | Stop-Process -Force; Start-Sleep -Seconds 2 }

function Save-Screenshot([string]$name) {
    $b = [Windows.Forms.Screen]::PrimaryScreen.Bounds
    $bmp = New-Object Drawing.Bitmap $b.Width, $b.Height
    $g = [Drawing.Graphics]::FromImage($bmp); $g.CopyFromScreen($b.Location, [Drawing.Point]::Empty, $b.Size)
    $codec = [Drawing.Imaging.ImageCodecInfo]::GetImageEncoders() | Where-Object MimeType -eq 'image/jpeg'
    $q = New-Object Drawing.Imaging.EncoderParameters 1
    $q.Param[0] = New-Object Drawing.Imaging.EncoderParameter ([Drawing.Imaging.Encoder]::Quality), ([long]60)
    $s = New-Object IO.MemoryStream; $bmp.Save($s, $codec, $q)
    Write-Host "SCREENSHOT $name $([Convert]::ToBase64String($s.ToArray()))"
    $g.Dispose(); $bmp.Dispose(); $s.Dispose()
}

function Set-Data([int]$count) {
    Get-ChildItem $localState -Filter 'openza_tasks.db*' -ErrorAction SilentlyContinue | Remove-Item -Force
    Copy-Item "$Work\data$count\openza_tasks.db" $localState
    $path = Join-Path $localState 'settings.avalonia.json'
    $settings = Get-Content $path -Raw | ConvertFrom-Json
    $settings.ShowGetStarted = $false; $settings.LastView = 'Inbox'; $settings.WindowMaximized = $true
    [IO.File]::WriteAllText($path, ($settings | ConvertTo-Json -Depth 10))
}

function Get-Memory($process) {
    $process.Refresh()
    $private = (Get-CimInstance Win32_PerfRawData_PerfProc_Process -Filter "IDProcess=$($process.Id)").WorkingSetPrivate
    '{0:N0};{1:N0};{2:N0}' -f ($process.WorkingSet64 / 1MB), ($private / 1MB), ($process.PrivateMemorySize64 / 1MB)
}

function Measure-Launch([string]$label, [int]$count, [string]$mode, [bool]$use, [bool]$shot) {
    Stop-App; Set-Data $count
    if ($mode -eq 'cold') { $status = [Cache]::Purge(); if ($status -ne 0) { Write-Host "standby purge status $status" } }
    Start-Sleep -Seconds 3
    $named = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::NameProperty), 'Sample task'
    $clock = [Diagnostics.Stopwatch]::StartNew()
    Start-Process "shell:AppsFolder\$family!App"
    $window = $null; $usable = $null; $process = $null
    while ($clock.Elapsed.TotalSeconds -lt 90 -and $null -eq $usable) {
        if (-not $process) { $process = Get-Process Openza.Tasks.Desktop -ErrorAction SilentlyContinue | Select-Object -First 1 }
        if ($process) {
            $process.Refresh()
            if ($process.MainWindowHandle -ne 0) {
                if ($null -eq $window) { $window = $clock.Elapsed.TotalSeconds }
                try {
                    $root = [Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
                    if ($root.FindFirst([Windows.Automation.TreeScope]::Descendants, $named)) { $usable = $clock.Elapsed.TotalSeconds }
                } catch { }
            }
        }
        Start-Sleep -Milliseconds 25
    }
    if ($null -eq $usable) { Write-Host "RESULT run $label n=$count $mode NO-LIST window=$window"; Save-Screenshot "$label-$count-nolist"; Stop-App; return }
    Start-Sleep -Seconds 8
    $idle = Get-Memory $process; $used = ''
    if ($shot) { Save-Screenshot "$label-$count-start" }
    if ($use) {
        $shell = New-Object -ComObject WScript.Shell
        [void]$shell.AppActivate($process.Id); Start-Sleep -Seconds 1
        foreach ($round in 1..3) {
            foreach ($view in 1..7) {
                [Windows.Forms.SendKeys]::SendWait("^$view"); Start-Sleep -Milliseconds 500
                [Windows.Forms.SendKeys]::SendWait('{DOWN 25}{ENTER}'); Start-Sleep -Milliseconds 500
                if ($shot -and $round -eq 1 -and $view -in 1, 6) { Save-Screenshot "$label-$count-view$view" }
                [Windows.Forms.SendKeys]::SendWait('{ESC}')
            }
            [Windows.Forms.SendKeys]::SendWait('^k'); [Windows.Forms.SendKeys]::SendWait('sample'); Start-Sleep -Milliseconds 800
            [Windows.Forms.SendKeys]::SendWait('{ESC}')
        }
        if ($shot) { [Windows.Forms.SendKeys]::SendWait('^,'); Start-Sleep -Seconds 2; Save-Screenshot "$label-$count-settings" }
        Start-Sleep -Seconds 5
        if ($process.HasExited) { Write-Host "RESULT run $label n=$count CRASHED-IN-USE" } else { $used = Get-Memory $process }
    }
    Write-Host ('RESULT run {0} n={1} {2} window={3:N2} usable={4:N2} idle={5} used={6}' -f $label, $count, $mode, $window, $usable, $idle, $used)
    Stop-App
}

function Test-Cli([string]$label) {
    Stop-App; Set-Data 50
    foreach ($command in @('--version', 'status --format json', 'task add CliCheck --priority high --label release', 'task list --format json', 'search CliCheck --format json', 'project list --format json', 'label list --format json', 'space list --format json', 'restore-point create --note check', 'restore-point list --format json', 'personal-cloud status --format json', 'sync status --provider todoist --direction push --scope pending')) {
        $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
        $out = & $cli ($command -split ' ') 2>&1 | Out-String
        $code = $LASTEXITCODE; $ErrorActionPreference = $old
        $short = ($out -replace '\s+', ' '); if ($short.Length -gt 160) { $short = $short.Substring(0, 160) }
        Write-Host "RESULT cli $label [$command] exit=$code chars=$($out.Length) $short"
    }
    $times = foreach ($i in 1..7) { (Measure-Command { & $cli status --format json | Out-Null }).TotalMilliseconds }
    Write-Host "RESULT cli $label status-ms-median=$([math]::Round(($times | Sort-Object)[3]))"
}

$variants = @('base', 'slim', 'r2r', 'trim') | Where-Object { Test-Path "$Work\$_.msix" }
foreach ($round in 1..5) {
    foreach ($name in $variants) {
        Write-Host "::group::Round $round $name"
        try {
            Get-AppxPackage Openza.OpenzaTasks | Remove-AppxPackage
            Add-AppxPackage -Path "$Work\$name.msix"
            $first = [Diagnostics.Stopwatch]::StartNew()
            Start-Process "shell:AppsFolder\$family!App"
            while ($first.Elapsed.TotalSeconds -lt 90 -and -not (Get-Process Openza.Tasks.Desktop -ErrorAction SilentlyContinue | Where-Object MainWindowHandle -ne 0)) { Start-Sleep -Milliseconds 50 }
            Write-Host ('RESULT first-launch {0} window={1:N2}' -f $name, $first.Elapsed.TotalSeconds)
            Start-Sleep -Seconds 12
            if ($round -eq 1) { Save-Screenshot "$name-first" }
            Stop-App
            foreach ($count in 50, 5000) {
                Measure-Launch $name $count 'warm-prime' $false $false
                Measure-Launch $name $count 'warm' ($round -le 2) ($round -eq 1)
                Measure-Launch $name $count 'cold' $false $false
            }
            if ($round -eq 1) { Test-Cli $name }
        }
        catch { Write-Host "RESULT run $name FAILED: $_ $($_.ScriptStackTrace)"; Stop-App }
        Write-Host '::endgroup::'
    }
}
Get-AppxPackage Openza.OpenzaTasks | Remove-AppxPackage
