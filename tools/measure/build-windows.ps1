# Builds Production MSIX variants of this commit on a disposable CI runner and reports what is in them.
param([Parameter(Mandatory)][string]$Work)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
New-Item -ItemType Directory -Force $Work | Out-Null
Add-Type -AssemblyName System.IO.Compression.FileSystem

$bin = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10/bin'
$sdk = Get-ChildItem $bin -Directory | Where-Object { Test-Path "$($_.FullName)/x64/makeappx.exe" } | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
$makeappx = "$($sdk.FullName)/x64/makeappx.exe"
$signtool = "$($sdk.FullName)/x64/signtool.exe"

$cert = New-SelfSignedCertificate -Type Custom -Subject 'CN=DAC3BFD1-0B27-4912-85AF-DB96E18108D1' -KeyUsage DigitalSignature `
    -CertStoreLocation 'Cert:\CurrentUser\My' -NotAfter (Get-Date).AddDays(1) -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
Export-Certificate -Cert $cert -FilePath "$Work/test.cer" | Out-Null
Import-Certificate -FilePath "$Work/test.cer" -CertStoreLocation 'Cert:\LocalMachine\TrustedPeople' | Out-Null

function Group-Name([string]$name) {
    switch -Regex ($name) {
        '\.pdb$' { 'Debug symbol files (.pdb)'; break }
        '(?i)onnxruntime|directml|Windows\.AI|Microsoft\.ML\.|MachineLearning|Windows\.Vision|Windows\.Imaging|Windows\.Generative|Windows\.Search|Windows\.Workloads|SemanticSearch' { 'Windows App SDK: AI and machine learning'; break }
        '(?i)libSkia|libHarfBuzz|av_libglesv2|SkiaSharp|HarfBuzz' { 'Drawing (Skia, HarfBuzz, ANGLE)'; break }
        '(?i)^(Assets/)' { 'Store icons'; break }
        '(?i)Avalonia|FluentIcons|MicroCom' { 'Avalonia and icons'; break }
        '(?i)Openza|^openza' { 'Openza itself'; break }
        '(?i)^Microsoft\.(UI|Windows|Graphics|Security|Web)|WindowsAppRuntime|WinUI|Xaml|DWrite|CoreMessaging|dcompi|dwm|wuceffects|marshal\.dll|Input|Widgets|Composition|WebView2|WinRT|Windows\.|\.mui$|\.pri$|\.winmd$' { 'Windows App SDK and Windows bindings'; break }
        '(?i)^(System\.|Microsoft\.CSharp|Microsoft\.VisualBasic|Microsoft\.Win32|mscor|clr|coreclr|hostfxr|hostpolicy|netstandard|WindowsBase|createdump|msquic)' { '.NET runtime'; break }
        default { 'Other libraries' }
    }
}

function Report([string]$msix, [string]$label) {
    $zip = [IO.Compression.ZipFile]::OpenRead($msix)
    $rows = $zip.Entries | ForEach-Object {
        $full = [Uri]::UnescapeDataString($_.FullName)
        $cli = $full.StartsWith('cli/')
        [pscustomobject]@{ Path = $full; Cli = $cli; Installed = $_.Length; Download = $_.CompressedLength
            Group = Group-Name ($full -replace '^cli/', '') }
    }
    $zip.Dispose()
    $mb = { param($v) '{0:N1}' -f ($v / 1MB) }
    Write-Host "RESULT size $label msix=$(& $mb (Get-Item $msix).Length)MB installed=$(& $mb ($rows | Measure-Object Installed -Sum).Sum)MB files=$($rows.Count)"
    foreach ($copy in @($false, $true)) {
        $rows | Where-Object Cli -eq $copy | Group-Object Group | ForEach-Object {
            [pscustomobject]@{ Name = $_.Name; I = ($_.Group | Measure-Object Installed -Sum).Sum; D = ($_.Group | Measure-Object Download -Sum).Sum; N = $_.Count }
        } | Sort-Object I -Descending | ForEach-Object {
            Write-Host "RESULT group $label $(if ($copy) { 'cli-folder' } else { 'app' }) | $($_.Name) | installed=$(& $mb $_.I) download=$(& $mb $_.D) files=$($_.N)"
        }
    }
    if ($label -eq 'base') {
        $rows | Sort-Object Installed -Descending | Select-Object -First 60 | ForEach-Object { Write-Host "TOP $($_.Path) installed=$($_.Installed) download=$($_.Download)" }
        $rows | ForEach-Object { Write-Host "FILE $($_.Path) $($_.Installed) $($_.Download)" }
    }
}

# Copies the command line into the app folder so both use one copy of the runtime and libraries.
function Merge-Cli([string]$layout) {
    $cli = Join-Path $layout 'cli'
    $same = 0; $new = 0; $different = @()
    Get-ChildItem $cli -Recurse -File | ForEach-Object {
        $relative = $_.FullName.Substring($cli.Length + 1)
        $target = Join-Path $layout $relative
        if (-not (Test-Path $target)) { New-Item -ItemType Directory -Force (Split-Path $target) | Out-Null; Move-Item $_.FullName $target; $script:new++ }
        elseif ((Get-FileHash $target).Hash -eq (Get-FileHash $_.FullName).Hash) { $script:same++ }
        else { $script:different += $relative }
    }
    Remove-Item $cli -Recurse -Force
    Write-Host "RESULT merge same=$script:same cli-only=$script:new different=$($script:different.Count): $($script:different -join ', ')"
    $manifest = Join-Path $layout 'AppxManifest.xml'
    (Get-Content $manifest -Raw).Replace('cli\openza.exe', 'openza.exe') | Set-Content $manifest -Encoding utf8
}

$projects = @('src/Openza.Tasks.Desktop/Openza.Tasks.Desktop.csproj', 'src/Openza.Tasks.Cli/Openza.Tasks.Cli.csproj') | ForEach-Object { Join-Path $repo $_ }
$variants = [ordered]@{
    base = @{ Slim = $false; Env = @{} }
    slim = @{ Slim = $true; Env = @{} }
    r2r  = @{ Slim = $true; Env = @{ PublishReadyToRun = 'true' } }
    trim = @{ Slim = $true; Env = @{ PublishReadyToRun = 'true'; PublishTrimmed = 'true'; TrimMode = 'partial'
              JsonSerializerIsReflectionEnabledByDefault = 'true'; TreatWarningsAsErrors = 'false'; SuppressTrimAnalysisWarnings = 'true' } }
}
foreach ($name in $variants.Keys) {
    Write-Host "::group::Build $name"
    $v = $variants[$name]
    git -C $repo checkout -q -- src
    Get-ChildItem "$repo/src" -Recurse -Directory -Include bin, obj | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    if ($v.Slim) {
        foreach ($p in $projects) {
            (Get-Content $p -Raw).Replace('Include="Microsoft.WindowsAppSDK" Version="2.0.1"', 'Include="Microsoft.WindowsAppSDK.Foundation" Version="2.0.20"') | Set-Content $p -Encoding utf8
        }
    }
    foreach ($k in $v.Env.Keys) { Set-Item "env:$k" $v.Env[$k] }
    try {
        $lines = & "$repo/scripts/windows/package-msix.ps1" -Channel Production -MakeAppxPath $makeappx 2>&1
        $lines | Where-Object { "$_" -notmatch 'payload file' } | Out-Host
        $msix = ("$($lines | Where-Object { "$_" -match '^MSIX: ' } | Select-Object -Last 1)").Substring(6).Trim()
        $layout = Join-Path (Split-Path $msix) 'layout'
        if ($v.Slim) {
            Get-ChildItem $layout -Recurse -Filter *.pdb | Remove-Item
            Report $msix "$name-before-merge"
            Merge-Cli $layout
            & $makeappx pack /d $layout /p "$Work/$name.msix" /o | Out-Null
            if ($LASTEXITCODE -ne 0) { throw 'pack failed' }
        }
        else { Copy-Item $msix "$Work/$name.msix" }
        Report "$Work/$name.msix" $name
        & $signtool sign /fd SHA256 /sha1 $cert.Thumbprint /s My "$Work/$name.msix" | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'sign failed' }
    }
    catch { Write-Host "RESULT build $name FAILED: $_"; $lines | Select-String 'error' | Select-Object -First 20 | Out-Host; Remove-Item "$Work/$name.msix" -ErrorAction SilentlyContinue }
    finally { foreach ($k in $v.Env.Keys) { Remove-Item "env:$k" } }
    Write-Host '::endgroup::'
}
git -C $repo checkout -q -- src

Write-Host '::group::Seed made-up tasks'
Get-ChildItem "$repo/src" -Recurse -Directory -Include bin, obj | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
dotnet build "$PSScriptRoot/Seed/Seed.csproj" -c Release -p:OpenzaSourceRoot="$repo/src" -o "$Work/seed-bin" | Out-Host
foreach ($n in 50, 5000) { dotnet "$Work/seed-bin/Seed.dll" "$Work/data$n/openza_tasks.db" $n; if ($LASTEXITCODE -ne 0) { throw 'seed failed' } }
Write-Host '::endgroup::'
