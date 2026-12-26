# Windows PowerShell 5.1, on a disposable CI runner only.
param([Parameter(Mandatory)][string]$Work)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'CI runners only.' }
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Drawing
$family = 'Openza.OpenzaTasks_q7pgk2crrc53t'
$aumid = "$family!App"
$localState = Join-Path $env:LOCALAPPDATA "Packages\$family\LocalState"
$script:failures = 0

function Pass($t) { Write-Host "RESULT PASS $t" }
function Fail($t) { Write-Host "RESULT FAIL $t"; $script:failures++ }
function Check($ok, $t) { if ($ok) { Pass $t } else { Fail $t } }
function Get-App { @(Get-Process Openza.Tasks.Desktop -ErrorAction SilentlyContinue) }
function Get-AppWindows { @(Get-App | Where-Object { $_.MainWindowHandle -ne 0 }) }
Add-Type -Namespace V -Name M -MemberDefinition '[DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y); [DllImport("user32.dll")] public static extern void mouse_event(int f, int x, int y, int d, int e);'
function Click-At($x, $y) { [V.M]::SetCursorPos([int]$x, [int]$y) | Out-Null; [V.M]::mouse_event(2, 0, 0, 0, 0); [V.M]::mouse_event(4, 0, 0, 0, 0) }
# Boxes that block the screen: the runner's own paging-file messages, and Openza's offer to restore
# tasks left over from an earlier section.
function Close-RunnerDialog {
    foreach ($pair in @(@('System Properties', 'OK'), @('Performance Options', 'Cancel'), @('Restore previous tasks?', 'Cancel'), @('System Properties', 'Cancel'))) {
        $d = [Windows.Automation.AutomationElement]::RootElement.FindFirst([Windows.Automation.TreeScope]::Descendants, (New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::NameProperty), $pair[0]))
        if (-not $d) { continue }
        $b = Find-Element $d 'name' $pair[1]
        if ($b) { $b.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke(); Write-Host "RESULT INFO closed: $($pair[0])"; Start-Sleep 2 }
    }
}
function Stop-App { Get-Process Openza.Tasks.Desktop, openza -ErrorAction SilentlyContinue | Stop-Process -Force; Start-Sleep 2 }
function Wait-Window([int]$seconds = 60) { $end = (Get-Date).AddSeconds($seconds); while ((Get-Date) -lt $end) { $w = Get-AppWindows; if ($w.Count) { Start-Sleep 6; return $w[0] }; Start-Sleep 1 }; $null }
function Open-App { (New-Object -ComObject Shell.Application).MinimizeAll(); Start-Sleep 1; Start-Process "shell:AppsFolder\$aumid"; $w = Wait-Window; if ($w) { Close-RunnerDialog }; $w }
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

# The command line, always by its bare name, as a person or an assistant would run it.
function Invoke-Openza([string[]]$arguments) {
    $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    $out = & openza @arguments 2>&1 | Out-String
    $script:code = $LASTEXITCODE; $ErrorActionPreference = $old
    $out
}
function Json([string[]]$arguments) { $text = Invoke-Openza ($arguments + @('-f', 'json')); if ($script:code -ne 0) { throw "openza $arguments exit $($script:code): $text" }; $text | ConvertFrom-Json }
function Test-Cli([string]$label) {
    try {
        $tag = "check-$(Get-Random)"
        $v = (Invoke-Openza @('--version')).Trim(); if ($script:code -ne 0) { throw "--version: $v" }
        $s = Json @('status'); if ($s.schemaVersion -ne 2 -or $s.data.channel -ne 'production') { throw 'status' }
        $id = (Json @('task', 'add', $tag)).data.id; if ($id -notlike 'task_*') { throw 'add' }
        if (-not (@((Json @('task', 'list')).data) | Where-Object id -eq $id)) { throw 'list json' }
        if ((Invoke-Openza @('task', 'list')) -notmatch $tag) { throw 'list text' }
        if ((Invoke-Openza @('task', 'list', '-f', 'tsv')) -notmatch $tag) { throw 'list tsv' }
        if (-not (@((Json @('search', $tag)).data) | Where-Object id -eq $id)) { throw 'search' }
        if (-not (Json @('task', 'complete', $id)).data.completed) { throw 'complete' }
        if (@((Json @('task', 'list')).data) | Where-Object id -eq $id) { throw 'still open' }
        if (-not (@((Json @('task', 'list', '--view', 'completed')).data) | Where-Object id -eq $id)) { throw 'completed list' }
        Pass "$label (openza $v): status, add, list (json, text, tsv), search, complete"
    }
    catch { Fail "$label`: $_" }
}
function Test-CliBoth([string]$label) {
    Stop-App; Test-Cli "$label, app closed"
    if (Open-App) { Test-Cli "$label, app open"; Check ((Get-App).Count -eq 1) "$label`: app still running after the commands" } else { Fail "$label`: app did not open" }
    Stop-App
}

# Terminals that are already open: started before an install or update, asked again after it.
function Start-Terminal([string]$exe, [string]$arguments) {
    $i = New-Object Diagnostics.ProcessStartInfo $exe, $arguments
    $i.UseShellExecute = $false; $i.RedirectStandardInput = $true; $i.RedirectStandardOutput = $true; $i.RedirectStandardError = $true
    [Diagnostics.Process]::Start($i)
}
function Test-Terminal($process, [string]$command, [string]$label) {
    $process.StandardInput.WriteLine($command); $process.StandardInput.WriteLine('exit'); $process.StandardInput.Close()
    $out = $process.StandardOutput.ReadToEnd() + $process.StandardError.ReadToEnd()
    Check ($out -match 'made with the Store release') $label
    if ($out -notmatch 'made with the Store release') { Write-Host $out }
}

function Test-OneWindow([string]$label) {
    Stop-App
    $first = Open-App; if (-not $first) { Fail "$label one window: app did not open"; return }
    Start-Process "shell:AppsFolder\$aumid"; Start-Sleep 15
    Check ((Get-AppWindows).Count -eq 1 -and -not $first.HasExited -and (Get-App).Count -eq 1) "$label one window: a second launch keeps one window and one process"
}

function Find-Element($root, [string]$property, [string]$value) {
    $p = if ($property -eq 'id') { [Windows.Automation.AutomationElement]::AutomationIdProperty } else { [Windows.Automation.AutomationElement]::NameProperty }
    $root.FindFirst([Windows.Automation.TreeScope]::Descendants, (New-Object Windows.Automation.PropertyCondition $p, $value))
}
function Get-StartupState { (Get-ItemProperty "HKCU:\Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData\$family\OpenzaTasksStartup" -ErrorAction SilentlyContinue).State }
function Test-SignIn([string]$label) {
    Stop-App
    $window = Open-App; if (-not $window) { Fail "$label sign-in: app did not open"; return }
    Close-RunnerDialog
    $root = [Windows.Automation.AutomationElement]::FromHandle($window.MainWindowHandle)
    # Press Settings in the sidebar with the mouse; keystrokes can land in another window.
    # The gear at the foot of the sidebar; the window is maximised on the runner.
    Click-At 26 688
    Start-Sleep 4
    $root = [Windows.Automation.AutomationElement]::FromHandle($window.MainWindowHandle)
    foreach ($id in 'QuickAddToggle', 'StartAtSignInToggle') {
        $e = Find-Element $root 'id' $id
        if (-not $e) { Fail "$label sign-in: switch $id not found"; Save-Screenshot "$label-settings-missing"; return }
        $t = $e.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
        if ($t.Current.ToggleState -ne 'On') { $t.Toggle() }
        Start-Sleep 4
    }
    Save-Screenshot "$label-signin"
    Check ((Get-StartupState) -eq 2) "$label sign-in: Windows records Openza's start-up entry as on (state $(Get-StartupState))"
}

function Test-Reminder([string]$label) {
    Stop-App
    [void][Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime]
    $title = "Reminder $label"
    $window = Open-App; if (-not $window) { Fail "$label reminder: app did not open"; return }
    $at = (Get-Date).ToUniversalTime().AddSeconds(100)
    $added = Invoke-Openza @('task', 'add', $title, '--reminder', $at.ToString('yyyy-MM-ddTHH:mm:ssZ'))
    if ($script:code -ne 0) { Write-Host "RESULT INFO $label reminder: add failed: $added" }
    Start-Sleep 25
    try {
        $scheduled = @([Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier($aumid).GetScheduledToastNotifications())
        Write-Host "RESULT INFO $label reminder: $($scheduled.Count) scheduled with Windows"
    } catch { Write-Host "RESULT INFO $label reminder: cannot read the schedule from outside: $_" }
    # Close the app, so the notification has to come from Windows and pressing it has to start Openza.
    [void]$window.CloseMainWindow(); Start-Sleep 4; Stop-App
    while ((Get-Date).ToUniversalTime() -lt $at.AddSeconds(3)) { Start-Sleep -Milliseconds 500 }
    Start-Sleep 8
    Save-Screenshot "$label-toast"
    $history = @([Windows.UI.Notifications.ToastNotificationManager]::History.GetHistory($aumid))
    Write-Host "RESULT INFO $label reminder: $($history.Count) in the notification history"
    if (-not $history.Count) { Fail "$label reminder: nothing delivered with the app closed"; return }
    Pass "$label reminder: Windows delivered the notification with the app closed"
    # The runner has Do not disturb on, so the notification waits in the notification centre.
    Close-RunnerDialog
    Add-Type -Namespace V -Name K -MemberDefinition '[DllImport("user32.dll")] public static extern void keybd_event(byte k, byte s, int f, int e);' -ErrorAction SilentlyContinue
    [V.K]::keybd_event(0x5B, 0, 0, 0); [V.K]::keybd_event(0x4E, 0, 0, 0); [V.K]::keybd_event(0x4E, 0, 2, 0); [V.K]::keybd_event(0x5B, 0, 2, 0)
    Start-Sleep 4
    Save-Screenshot "$label-notification-centre"
    $toast = Find-Element ([Windows.Automation.AutomationElement]::RootElement) 'name' $title
    if ($toast) { Write-Host "RESULT INFO $label reminder: notification text at $($toast.Current.BoundingRectangle) in $($toast.Current.ClassName)" }
    if ($toast) { $t = $toast.Current.BoundingRectangle; Click-At ($t.X + $t.Width / 2) ($t.Y + $t.Height / 2) }
    else { Click-At ([Windows.Forms.Screen]::PrimaryScreen.Bounds.Width - 180) 268 }
    $w = Wait-Window 30
    Save-Screenshot "$label-toast-pressed"
    Write-Host "RESULT INFO $label reminder: after pressing, processes: $((Get-Process Openza* -ErrorAction SilentlyContinue | ForEach-Object { "$($_.ProcessName) window=$($_.MainWindowHandle)" }) -join '; ')"
    Check ($null -ne $w) "$label reminder: pressing the notification starts Openza"
    [Windows.Forms.SendKeys]::SendWait('{ESC}'); Start-Sleep 1
    Get-WinEvent -FilterHashtable @{ LogName = 'Application', 'System'; StartTime = $at.ToLocalTime() } -ErrorAction SilentlyContinue |
        Where-Object { $_.Message -match 'Openza|9B0F6A52' } | Select-Object -First 4 |
        ForEach-Object { Write-Host "RESULT INFO $label event $($_.ProviderName) $($_.Id): $(($_.Message -replace '\s+', ' ').Substring(0, [Math]::Min(600, ($_.Message -replace '\s+', ' ').Length)))" }
    # What Windows does for a press on a notification: start the registered COM server.
    Stop-App
    try { [void][Activator]::CreateInstance([Type]::GetTypeFromCLSID([Guid]'9B0F6A52-3C41-4E0B-9C6A-7E2D5B1A8F10')); $answer = 'answered' } catch { $answer = "$_" }
    Start-Sleep 8
    Write-Host "RESULT INFO $label notification server: $answer; processes: $((Get-App | ForEach-Object { "window=$($_.MainWindowHandle)" }) -join ' ')"
    Stop-App
    [Windows.UI.Notifications.ToastNotificationManager]::History.Clear($aumid)
}

function Reset-Package { Stop-App; Get-AppxPackage Openza.OpenzaTasks | Remove-AppxPackage }
function Invoke-Section([string]$name, [scriptblock]$body) { Write-Host "::group::$name"; try { & $body } catch { Fail "$name`: $_ $($_.ScriptStackTrace)" }; Write-Host '::endgroup::' }

Invoke-Section 'The same checks on main, for comparison' {
    Reset-Package; Add-AppxPackage -Path "$Work\main.msix"
    [void](Open-App); Stop-App
    Test-OneWindow 'main'
    Test-SignIn 'main'
    Test-Reminder 'main'
}
Reset-Package
Invoke-Section 'Update from the Store release' {
    Add-AppxPackage -Path "$Work\store.msix"
    [void](Open-App); Stop-App
    [void](Invoke-Openza @('task', 'add', 'made with the Store release'))
    $cmd = Start-Terminal 'cmd.exe' '/q /k'; $cmd.StandardInput.WriteLine('openza --version')
    $ps = Start-Terminal 'powershell.exe' '-NoProfile -NonInteractive -Command -'; $ps.StandardInput.WriteLine('openza --version')
    Start-Sleep 8
    Add-AppxPackage -Path "$Work\candidate.msix" -ForceApplicationShutdown
    Write-Host "RESULT INFO updated to $((Get-AppxPackage Openza.OpenzaTasks).Version)"
    Test-Terminal $cmd 'openza task list' 'a Command Prompt open during the update still runs openza'
    Test-Terminal $ps 'openza task list' 'a PowerShell window open during the update still runs openza'
    Check ([bool](@((Json @('task', 'list')).data) | Where-Object title -eq 'made with the Store release')) 'task made with the Store release is listed after the update'
    Test-CliBoth 'Windows updated from 2.0.0'
    Test-OneWindow 'updated'
    Test-SignIn 'updated'
    Test-Reminder 'updated'
}
Invoke-Section 'Fresh install of this change' {
    Reset-Package; Add-AppxPackage -Path "$Work\candidate.msix"
    [void](Open-App); Stop-App
    Test-CliBoth 'Windows fresh install'
    Test-OneWindow 'fresh'
    Test-SignIn 'fresh'
    Test-Reminder 'fresh'
}
Reset-Package
Write-Host "RESULT DONE windows failures=$script:failures"
if ($script:failures) { exit 1 }
