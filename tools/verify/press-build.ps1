param([Parameter(Mandatory)][string]$Work)
$ErrorActionPreference = 'Stop'
$root = (Get-Location).Path
New-Item -ItemType Directory -Force $Work | Out-Null
$bin = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10/bin'
$sdk = Get-ChildItem $bin -Directory | Where-Object { Test-Path "$($_.FullName)/x64/makeappx.exe" } | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
$cert = New-SelfSignedCertificate -Type Custom -Subject 'CN=DAC3BFD1-0B27-4912-85AF-DB96E18108D1' -KeyUsage DigitalSignature `
    -CertStoreLocation 'Cert:\CurrentUser\My' -NotAfter (Get-Date).AddDays(1) -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
Export-Certificate -Cert $cert -FilePath "$Work/test.cer" | Out-Null
Import-Certificate -FilePath "$Work/test.cer" -CertStoreLocation 'Cert:\LocalMachine\TrustedPeople' | Out-Null
function Edit-File($path, $old, $new) {
    $text = Get-Content $path -Raw
    if (-not $text.Contains($old)) { throw "not found in $path`: $old" }
    Set-Content $path $text.Replace($old, $new) -Encoding utf8
}
$trace = 'System.IO.File.AppendAllText(@"C:\Users\Public\openza-trace.txt", '
foreach ($name in 'before', 'after') {
    $desktop = "$root/$name/src/Openza.Tasks.Desktop"
    Edit-File "$desktop/Program.cs" 'public static void Main(string[] args)' "public static void Main(string[] args) { $trace`$`"start elevated={System.Environment.IsPrivilegedProcess} args={string.Join(' ', args)}\n`"); Run(args); $trace`"main returned\n`"); }`n    private static void Run(string[] args)"
    Edit-File "$desktop/Services/Reminders/ReminderActivations.cs" 'Waiting.Enqueue(action);' "Waiting.Enqueue(action); $trace`$`"answer {action.Kind}\n`");"
    Write-Host "::group::Build $name"
    $lines = & "$root/$name/scripts/windows/package-msix.ps1" -Channel Production -MakeAppxPath "$($sdk.FullName)/x64/makeappx.exe" 2>&1
    $lines | Where-Object { "$_" -notmatch 'payload file|Processing ' } | Out-Host
    $msix = ("$($lines | Where-Object { "$_" -match '^MSIX: ' } | Select-Object -Last 1)").Substring(6).Trim()
    Copy-Item $msix "$Work/$name.msix"
    & "$($sdk.FullName)/x64/signtool.exe" sign /fd SHA256 /sha1 $cert.Thumbprint /s My "$Work/$name.msix" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'sign failed' }
    Write-Host '::endgroup::'
}
