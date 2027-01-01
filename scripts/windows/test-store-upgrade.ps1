[CmdletBinding()]
param(
    # Checkout of the release that is live in the Microsoft Store.
    [Parameter(Mandatory)] [string]$BaselineRoot,
    # Checkout of the candidate update.
    [Parameter(Mandatory)] [string]$CandidateRoot,
    # Folder for screenshots, snapshots and logs. Holds synthetic data only.
    [Parameter(Mandatory)] [string]$OutputDirectory
)

# Installs the Store release's Production package on a throwaway Windows machine, gives it
# synthetic tasks, settings and a Personal Cloud pairing, updates it in place to the candidate
# package, and checks that everything carried over. Both packages are signed with a temporary
# test certificate that never leaves the machine; this is not Store signing.
#
# It replaces any installed Openza Tasks, so it runs only on a disposable CI runner.

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if ($env:GITHUB_ACTIONS -ne 'true') {
    throw 'This test installs and replaces the Production Openza Tasks package. It runs only on a disposable GitHub Actions runner.'
}
if (Get-AppxPackage -Name 'Openza.OpenzaTasks') {
    throw 'Openza Tasks is already installed on this machine. Refusing to replace it.'
}

$publisher = 'CN=DAC3BFD1-0B27-4912-85AF-DB96E18108D1'
$expectedFamily = 'Openza.OpenzaTasks_q7pgk2crrc53t'
$cloudOrigin = 'https://openza-cloud.example.invalid/'
$BaselineRoot = (Resolve-Path $BaselineRoot).Path
$CandidateRoot = (Resolve-Path $CandidateRoot).Path
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$OutputDirectory = (Resolve-Path $OutputDirectory).Path
$work = Join-Path $env:RUNNER_TEMP 'openza-store-upgrade'
New-Item -ItemType Directory -Force -Path $work | Out-Null
$failures = [System.Collections.Generic.List[string]]::new()

function Step([string]$text) { Write-Host "::group::$text" }
function EndStep { Write-Host "::endgroup::" }
function Fail([string]$text) { $failures.Add($text); Write-Host "::error::$text" }

function Find-SdkTool([string]$name) {
    $bin = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10/bin'
    $tool = Get-ChildItem -LiteralPath $bin -Directory |
        Where-Object { Test-Path (Join-Path $_.FullName "x64/$name") } |
        Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
    if (-not $tool) { throw "$name was not found in the Windows SDK." }
    Join-Path $tool.FullName "x64/$name"
}

function Build-Package([string]$root, [string]$label) {
    Step "Build $label Production MSIX"
    & (Join-Path $root 'scripts/windows/package-msix.ps1') -Channel Production -MakeAppxPath $makeappx 2>&1 |
        Tee-Object -Variable lines | Out-Host
    $line = $lines | ForEach-Object { "$_" } | Where-Object { $_ -match '^MSIX: ' } | Select-Object -Last 1
    if (-not $line) { throw "The $label package build printed no MSIX path." }
    $path = $line.Substring(6).Trim()
    EndStep
    $path
}

function Read-Manifest([string]$package, [string]$label) {
    $inspect = Join-Path $work "inspect-$label"
    $unpack = & $makeappx unpack /p $package /d $inspect /o 2>&1
    if ($LASTEXITCODE -ne 0) { $unpack | Out-Host; throw "Could not unpack the $label package." }
    [xml]$manifest = Get-Content (Join-Path $inspect 'AppxManifest.xml') -Raw
    [pscustomobject]@{
        Manifest = $manifest
        Channel = (Get-Content (Join-Path $inspect '.openza-channel') -Raw).Trim()
        Root = $inspect
    }
}

function Invoke-WindowsPowerShell([string]$script) {
    # PasswordVault is a WinRT type, which Windows PowerShell 5.1 loads directly.
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($script))
    $result = & powershell.exe -NoProfile -NonInteractive -EncodedCommand $encoded
    if ($LASTEXITCODE -ne 0) { throw "Windows PowerShell step failed: $result" }
    $result
}

function Save-Screenshot([string]$name) {
    Add-Type -AssemblyName System.Windows.Forms, System.Drawing
    $bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $bitmap = [System.Drawing.Bitmap]::new($bounds.Width, $bounds.Height)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $graphics.CopyFromScreen($bounds.Location, [System.Drawing.Point]::Empty, $bounds.Size)
    $path = Join-Path $OutputDirectory "$name.png"
    $bitmap.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    # Also print a small JPEG into the log, for reviewers who cannot download artifacts.
    $small = [System.Drawing.Bitmap]::new($bitmap, [int]($bounds.Width / 2), [int]($bounds.Height / 2))
    $jpeg = [System.Drawing.Imaging.ImageCodecInfo]::GetImageEncoders() | Where-Object { $_.MimeType -eq 'image/jpeg' }
    $quality = [System.Drawing.Imaging.EncoderParameters]::new(1)
    $quality.Param[0] = [System.Drawing.Imaging.EncoderParameter]::new([System.Drawing.Imaging.Encoder]::Quality, [long]70)
    $stream = [IO.MemoryStream]::new()
    $small.Save($stream, $jpeg, $quality)
    Write-Host "SCREENSHOT-BEGIN $name"
    Write-Host ([Convert]::ToBase64String($stream.ToArray()))
    Write-Host "SCREENSHOT-END $name"
    # The taskbar again at full size, to check how Windows draws the app's icon there.
    $strip = $bitmap.Clone([System.Drawing.Rectangle]::new(0, $bounds.Height - 48, $bounds.Width, 48), $bitmap.PixelFormat)
    $strip.Save((Join-Path $OutputDirectory "$name-taskbar.png"), [System.Drawing.Imaging.ImageFormat]::Png)
    $stripStream = [IO.MemoryStream]::new()
    $strip.Save($stripStream, [System.Drawing.Imaging.ImageFormat]::Png)
    Write-Host "SCREENSHOT-BEGIN $name-taskbar"
    Write-Host ([Convert]::ToBase64String($stripStream.ToArray()))
    Write-Host "SCREENSHOT-END $name-taskbar"
    $stripStream.Dispose(); $strip.Dispose()
    $stream.Dispose(); $small.Dispose(); $graphics.Dispose(); $bitmap.Dispose()
}

function Start-OpenzaTasks([string]$label, [int]$seconds = 40) {
    Step "Launch $label"
    Start-Process "shell:AppsFolder\$expectedFamily!App"
    $deadline = (Get-Date).AddSeconds($seconds)
    $process = $null
    while ((Get-Date) -lt $deadline) {
        $process = Get-Process -Name 'Openza.Tasks.Desktop' -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
        if ($process) { break }
        Start-Sleep -Seconds 1
    }
    if (-not $process) {
        Save-Screenshot "$label-no-window"
        Fail "$label did not open a window within $seconds seconds."
        EndStep
        return
    }
    Write-Host "$label window: '$($process.MainWindowTitle)' (process $($process.Id))"
    Start-Sleep -Seconds 20
    Save-Screenshot $label
    if ($process.HasExited) { Fail "$label exited on its own after opening (exit code $($process.ExitCode))." }
    else {
        [void]$process.CloseMainWindow()
        if (-not $process.WaitForExit(20000)) { Fail "$label did not close within 20 seconds; stopping it."; $process.Kill() }
    }
    Get-Process -Name 'Openza.Tasks.Desktop', 'openza' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 2
    EndStep
}

function Build-UpgradeCheck([string]$sourceRoot, [string]$label) {
    $copy = Join-Path $work "upgrade-check-$label"
    Copy-Item -Recurse -Force (Join-Path $CandidateRoot 'tools/Openza.Tasks.UpgradeCheck') $copy
    $out = Join-Path $work "upgrade-check-$label-bin"
    & dotnet build (Join-Path $copy 'Openza.Tasks.UpgradeCheck.csproj') -c Release "-p:OpenzaSourceRoot=$sourceRoot/src" -o $out | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "The $label upgrade check did not build." }
    Join-Path $out 'Openza.Tasks.UpgradeCheck.dll'
}

function Get-FileHashes([string]$folder) {
    $hashes = [ordered]@{}
    Get-ChildItem -LiteralPath $folder -File -Recurse | Sort-Object FullName | ForEach-Object {
        $hashes[$_.FullName.Substring($folder.Length)] = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
    }
    $hashes
}

$makeappx = Find-SdkTool 'makeappx.exe'
$signtool = Find-SdkTool 'signtool.exe'

# 1. Build both packages from source and compare their identities.
$baselinePackage = Build-Package $BaselineRoot 'baseline'
$candidatePackage = Build-Package $CandidateRoot 'candidate'
Step 'Inspect packages'
$baselineInfo = Read-Manifest $baselinePackage 'baseline'
$candidateInfo = Read-Manifest $candidatePackage 'candidate'
foreach ($info in @($baselineInfo, $candidateInfo)) {
    $identity = $info.Manifest.Package.Identity
    Write-Host "Package $($identity.Name) $($identity.Version) $($identity.ProcessorArchitecture) publisher $($identity.Publisher), channel marker $($info.Channel)"
}
$b = $baselineInfo.Manifest.Package; $c = $candidateInfo.Manifest.Package
if ($c.Identity.Name -cne $b.Identity.Name -or $c.Identity.Publisher -cne $b.Identity.Publisher -or $c.Identity.ProcessorArchitecture -cne $b.Identity.ProcessorArchitecture) {
    Fail 'The candidate package identity does not match the Store package.'
}
if ([version]$c.Identity.Version -le [version]$b.Identity.Version) {
    Fail "The candidate version $($c.Identity.Version) is not higher than the Store version $($b.Identity.Version); the Store would reject it as an update."
}
if ($candidateInfo.Channel -cne 'Production') { Fail "The candidate channel marker is '$($candidateInfo.Channel)', not Production." }
if ($c.Applications.Application.Id -cne $b.Applications.Application.Id) { Fail 'The application id changed; Start menu pins and the Store listing would break.' }
foreach ($file in @('Openza.Tasks.Desktop.exe', 'openza.exe')) {
    if (-not (Test-Path (Join-Path $candidateInfo.Root $file))) { Fail "The candidate package is missing $file." }
}
EndStep

# 2. Sign copies with a temporary test certificate whose subject matches the Store publisher,
#    so the packages install under the real package family name.
Step 'Sign test copies'
$cert = New-SelfSignedCertificate -Type Custom -Subject $publisher -KeyUsage DigitalSignature -FriendlyName 'Openza CI throwaway test signing' `
    -CertStoreLocation 'Cert:\CurrentUser\My' -NotAfter (Get-Date).AddDays(1) `
    -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
$cerPath = Join-Path $work 'test-signing.cer'
Export-Certificate -Cert $cert -FilePath $cerPath | Out-Null
Import-Certificate -FilePath $cerPath -CertStoreLocation 'Cert:\LocalMachine\TrustedPeople' | Out-Null
$signed = @{}
foreach ($pair in @(@('baseline', $baselinePackage), @('candidate', $candidatePackage))) {
    $copy = Join-Path $work "$($pair[0])-signed.msix"
    Copy-Item $pair[1] $copy -Force
    & $signtool sign /fd SHA256 /sha1 $cert.Thumbprint /s My $copy | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Signing the $($pair[0]) test copy failed." }
    $signed[$pair[0]] = $copy
}
EndStep

# 3. Install the Store release and let it start once, as a fresh Store install does.
Step 'Install the Store release'
Add-AppxPackage -Path $signed.baseline
$installed = Get-AppxPackage -Name 'Openza.OpenzaTasks'
Write-Host "Installed $($installed.PackageFullName)"
if ($installed.PackageFamilyName -cne $expectedFamily) { Fail "Installed family $($installed.PackageFamilyName), expected $expectedFamily." }
$localState = Join-Path $env:LOCALAPPDATA "Packages/$expectedFamily/LocalState"
EndStep
Start-OpenzaTasks 'store-release-first-start'
foreach ($file in @('settings.avalonia.json', 'windows-continuity-v1/complete.json')) {
    if (-not (Test-Path (Join-Path $localState $file))) { Fail "The Store release did not create $file on first start." }
}

# 4. Give the Store release synthetic data, settings and a Personal Cloud pairing.
Step 'Seed synthetic data with the Store release code'
$seeder = Build-UpgradeCheck $BaselineRoot 'baseline'
$verifier = Build-UpgradeCheck $CandidateRoot 'candidate'
Get-ChildItem -LiteralPath $localState -Filter 'openza_tasks.db*' | Remove-Item -Force
$snapshot = Join-Path $OutputDirectory 'snapshot.json'
& dotnet $seeder seed $localState $snapshot | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'Seeding failed.' }

$settingsPath = Join-Path $localState 'settings.avalonia.json'
$settings = Get-Content $settingsPath -Raw | ConvertFrom-Json
$settings.Theme = 'Dark'
$settings.LastView = 'NextActions'
$settings.ShowGetStarted = $false
$settings.TaskViewSettings = [pscustomobject]@{
    'space_default|next|all' = [pscustomobject]@{ SortIndex = 3; SortDirectionIndex = 0; GroupIndex = 2; PriorityFilterIndex = 0; RepeatFilterIndex = 0; LabelFilterId = $null }
}
$settings | ConvertTo-Json -Depth 10 | Set-Content -Path $settingsPath -Encoding utf8

$sha = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($cloudOrigin))
$credentialKey = 'personal-cloud-device-' + [Convert]::ToHexString($sha).ToLowerInvariant()
$refresh = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(24)).ToLowerInvariant()
$credentialValue = @{ serviceOrigin = $cloudOrigin; instanceId = 'inst_test'; deviceId = 'dev_test'; refreshCredential = $refresh } | ConvertTo-Json -Compress
$resource = "Openza.Tasks.Desktop/$expectedFamily/tasks"
$vaultScript = @"
`$null = [Windows.Security.Credentials.PasswordVault, Windows.Security.Credentials, ContentType = WindowsRuntime]
`$vault = [Windows.Security.Credentials.PasswordVault]::new()
`$vault.Add([Windows.Security.Credentials.PasswordCredential]::new('$resource', '$credentialKey', '$($credentialValue.Replace("'", "''"))'))
"@
Invoke-WindowsPowerShell $vaultScript | Out-Null
EndStep

Start-OpenzaTasks 'store-release-with-data'
$settingsBefore = Get-Content $settingsPath -Raw | ConvertFrom-Json
Copy-Item $settingsPath (Join-Path $OutputDirectory 'settings-store-release.json')
if ($settingsBefore.WindowsCloudRecoveryRequired) { Fail 'The Store release itself flagged the synthetic Personal Cloud pairing for recovery; the test data is not valid.' }
$archive = Join-Path $localState 'windows-continuity-v1'
$archiveBefore = Get-FileHashes $archive

# 5. Update in place to the candidate, as the Store does, and start it.
Step 'Update to the candidate'
Add-AppxPackage -Path $signed.candidate -ForceApplicationShutdown
$updated = Get-AppxPackage -Name 'Openza.OpenzaTasks'
Write-Host "Updated to $($updated.PackageFullName)"
if ($updated.Version -ne $c.Identity.Version) { Fail "Installed version is $($updated.Version) after the update, expected $($c.Identity.Version)." }
if (-not (Test-Path (Join-Path $localState 'openza_tasks.db'))) { Fail 'The package update removed the task database.' }
EndStep
Start-OpenzaTasks 'candidate-after-update'

# 6. Check what carried over.
Step 'Check settings'
$settingsAfter = Get-Content $settingsPath -Raw | ConvertFrom-Json
Copy-Item $settingsPath (Join-Path $OutputDirectory 'settings-candidate.json')
foreach ($property in $settingsBefore.PSObject.Properties) {
    if ($property.Name -ceq 'WindowsContinuityNotices') {
        # The candidate replaces the saved sentences with what is still left to do. Here automatic
        # sync is off on a paired computer and nothing else needs the person.
        $expected = if (@($property.Value) -cmatch '^(Windows transition:|moved:sync$)') { 'moved:sync' } else { '' }
        $actual = @($settingsAfter.WindowsContinuityNotices) -join ', '
        if ($actual -cne $expected) { Fail "Expected the Windows move notes '$expected' after the update, found '$actual'." }
        continue
    }
    $after = $settingsAfter.PSObject.Properties[$property.Name]
    if (-not $after) { Fail "Setting $($property.Name) disappeared after the update."; continue }
    # A newer version records itself and may queue or remember its What's new note.
    if ($property.Name -cin @('LastAppVersion', 'PendingWhatsNewVersion', 'LastWhatsNewVersion')) {
        $release = ([version]$c.Identity.Version).ToString(3)
        $allowed = @($release)
        if ($property.Name -ceq 'PendingWhatsNewVersion') { $allowed += $null }
        if ($property.Name -ceq 'LastWhatsNewVersion') { $allowed += $property.Value }
        if ($after.Value -cnotin $allowed) { Fail "Setting $($property.Name) is '$($after.Value)' after the update, expected '$release'." }
        continue
    }
    $beforeJson = $property.Value | ConvertTo-Json -Depth 10 -Compress
    $afterJson = $after.Value | ConvertTo-Json -Depth 10 -Compress
    if ($beforeJson -cne $afterJson) { Fail "Setting $($property.Name) changed after the update: $beforeJson -> $afterJson" }
}
# A newer release line must have queued or shown its What's new note.
$release = ([version]$c.Identity.Version).ToString(3)
$newerLine = ([version]$c.Identity.Version).ToString(2) -cne ([version]$b.Identity.Version).ToString(2)
if ($newerLine -and $settingsAfter.PendingWhatsNewVersion -cne $release -and $settingsAfter.LastWhatsNewVersion -cne $release) {
    Fail "The update left no What's new note for $release."
}
$added = $settingsAfter.PSObject.Properties.Name | Where-Object { -not $settingsBefore.PSObject.Properties[$_] }
Write-Host "Settings added by the candidate: $($added -join ', ')"
EndStep

Step 'Check the transition archive'
$archiveAfter = Get-FileHashes $archive
if (($archiveBefore | ConvertTo-Json) -cne ($archiveAfter | ConvertTo-Json)) { Fail 'The update changed the retained Windows transition archive.' }
EndStep

Step 'Check tasks and Personal Cloud data'
& dotnet $verifier verify $localState $snapshot | Out-Host
if ($LASTEXITCODE -ne 0) { Fail 'Data written by the Store release changed after the update (see the upgrade check output).' }
EndStep

Step 'Check the Personal Cloud credential'
$readScript = @"
`$null = [Windows.Security.Credentials.PasswordVault, Windows.Security.Credentials, ContentType = WindowsRuntime]
`$credential = [Windows.Security.Credentials.PasswordVault]::new().Retrieve('$resource', '$credentialKey')
`$credential.RetrievePassword()
`$credential.Password
"@
$stored = Invoke-WindowsPowerShell $readScript
if ("$stored" -cne $credentialValue) { Fail 'The Personal Cloud device credential changed or disappeared after the update.' }
EndStep

Step 'Check the packaged command line'
$cli = Join-Path $env:LOCALAPPDATA 'Microsoft/WindowsApps/openza.exe'
if (-not (Test-Path $cli)) { Fail 'The openza command alias was not registered by the update.' }
else {
    $status = & $cli personal-cloud status --format json | Out-String
    Write-Host $status
    $parsed = $status | ConvertFrom-Json
    if (-not $parsed.data.connected) { Fail 'The packaged command line does not see the Personal Cloud pairing.' }
    if ($parsed.data.pendingChanges -lt 1) { Fail 'The packaged command line lost the pending Personal Cloud changes.' }
    $tasks = & $cli task list --format json | Out-String | ConvertFrom-Json
    Write-Host "Packaged command line lists $(@($tasks.data).Count) open tasks."
    if (@($tasks.data).Count -lt 1) { Fail 'The packaged command line lists no tasks after the update.' }
}
EndStep

# 7. Start menu entry and icons, as Windows shows them after the update.
Step 'Check the Start menu entry'
$startApps = Invoke-WindowsPowerShell "Get-StartApps | Where-Object { `$_.AppID -like '$expectedFamily!*' } | ForEach-Object { `$_.Name + '|' + `$_.AppID }"
Write-Host "Start menu entries: $($startApps -join '; ')"
$entries = @($startApps | Where-Object { $_ })
if ($entries.Count -ne 1) { Fail "Expected one Start menu entry for Openza Tasks, found $($entries.Count)." }
elseif (($entries[0] -split '\|')[0] -cne 'Openza Tasks') { Fail "The Start menu entry is named '$(($entries[0] -split '\|')[0])', expected 'Openza Tasks'." }
[xml]$installedManifest = Get-Content (Join-Path $updated.InstallLocation 'AppxManifest.xml') -Raw
$visual = $installedManifest.Package.Applications.Application.VisualElements
$logos = @($installedManifest.Package.Properties.Logo, $visual.Square44x44Logo, $visual.Square150x150Logo, $visual.DefaultTile.Wide310x150Logo) | Where-Object { $_ }
foreach ($logo in $logos) {
    $folder = Join-Path $updated.InstallLocation (Split-Path $logo -Parent)
    $stem = [IO.Path]::GetFileNameWithoutExtension($logo)
    $found = @(Get-ChildItem -LiteralPath $folder -Filter "$stem*.png" -ErrorAction SilentlyContinue)
    if ($found.Count -eq 0) { Fail "The installed package has no image for $logo." }
    else { Write-Host "$logo -> $($found.Count) file(s), e.g. $($found[0].Name) ($($found[0].Length) bytes)" }
}
EndStep

# 8. A second launch while the app is open must bring the open window forward, not open a second one.
Step 'Check a second launch while open'
Start-Process "shell:AppsFolder\$expectedFamily!App"
$deadline = (Get-Date).AddSeconds(40)
$first = $null
while ((Get-Date) -lt $deadline -and -not $first) {
    $first = Get-Process -Name 'Openza.Tasks.Desktop' -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
    if (-not $first) { Start-Sleep -Seconds 1 }
}
if (-not $first) { Fail 'The app did not open a window for the second-launch check.' }
else {
    Start-Sleep -Seconds 10
    Start-Process "shell:AppsFolder\$expectedFamily!App"
    Start-Sleep -Seconds 20
    Save-Screenshot 'candidate-second-launch'
    $windows = @(Get-Process -Name 'Openza.Tasks.Desktop' -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 })
    Write-Host "Processes with a window after the second launch: $($windows.Count)"
    if ($windows.Count -ne 1) { Fail "A second launch left $($windows.Count) windows open, expected the one already open." }
    if ($first.HasExited) { Fail 'The first window closed when the app was launched a second time.' }
}
Get-Process -Name 'Openza.Tasks.Desktop', 'openza' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 2
EndStep

Get-AppxPackage -Name 'Openza.OpenzaTasks' | Remove-AppxPackage
if ($failures.Count -gt 0) {
    Write-Host "Store update check found $($failures.Count) problem(s):"
    $failures | ForEach-Object { Write-Host " - $_" }
    exit 1
}
Write-Host 'Store update check passed.'
