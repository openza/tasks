[CmdletBinding()]
param(
    [string]$Channel = 'Dev',
    [string]$CertificatePath,
    [Security.SecureString]$CertificatePassword = [Security.SecureString]::new(),
    [string]$MakeAppxPath = 'makeappx.exe',
    [string]$SignToolPath = 'signtool.exe'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if ($Channel -cne 'Dev' -and $Channel -cne 'Production') {
    throw 'MSIX packaging supports only Dev and Production. Preview is rejected.'
}
if ($env:OS -ne 'Windows_NT') { throw 'MSIX packaging requires Windows.' }
$makeappxCommand = Get-Command $MakeAppxPath -ErrorAction SilentlyContinue
$makeappx = if ($makeappxCommand) { $makeappxCommand.Source } else { $null }
if (-not $makeappx -and $MakeAppxPath -ceq 'makeappx.exe') {
    $windowsSdkBin = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10/bin'
    $makeappxSdk = Get-ChildItem -LiteralPath $windowsSdkBin -Directory -ErrorAction SilentlyContinue |
        Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'x64/MakeAppx.exe') } |
        Sort-Object { [version]$_.Name } -Descending |
        Select-Object -First 1
    if ($makeappxSdk) {
        $makeappx = Join-Path $makeappxSdk.FullName 'x64/MakeAppx.exe'
    }
}
if (-not $makeappx) {
    throw 'MakeAppx was not found. Set -MakeAppxPath or install the Windows 10 SDK.'
}
Write-Output "Using MakeAppx: $makeappx"
$makepri = Join-Path (Split-Path $makeappx -Parent) 'makepri.exe'
if (-not (Test-Path -LiteralPath $makepri)) { throw 'MakePri was not found next to MakeAppx. Install the Windows 10 SDK.' }
$signtool = $null
if ($CertificatePath) {
    $CertificatePath = (Resolve-Path -LiteralPath $CertificatePath).Path
    $signtool = (Get-Command $SignToolPath -ErrorAction Stop).Source
}

$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$output = Join-Path $repo 'artifacts/msix'
$build = Join-Path $output ([Guid]::NewGuid().ToString('N'))
$layout = Join-Path $build 'layout'
New-Item -ItemType Directory -Path $layout -Force | Out-Null

Push-Location $repo
try {
    $project = 'src/Openza.Tasks.Desktop/Openza.Tasks.Desktop.csproj'
    $cliProject = 'src/Openza.Tasks.Cli/Openza.Tasks.Cli.csproj'
    $profile = @()
    if ($Channel -ceq 'Production') {
        $project = 'src/Openza.Tasks.Desktop/Openza.Tasks.Desktop.Package.csproj'
        $cliProject = 'src/Openza.Tasks.Cli/Openza.Tasks.Cli.Package.csproj'
        [xml]$productionManifest = Get-Content (Join-Path $repo 'packaging/windows/Package.Production.appxmanifest') -Raw
        $packageVersion = [Version]$productionManifest.Package.Identity.Version
        if ($packageVersion.Revision -ne 0) { throw 'Production package version must end in revision 0.' }
        $productVersion = $packageVersion.ToString(3)
        $profile = @('-p:OpenzaPackagingProfile=Production', "-p:Version=$productVersion",
            "-p:AssemblyVersion=$packageVersion", "-p:FileVersion=$packageVersion",
            "-p:InformationalVersion=$productVersion", '-p:IncludeSourceRevisionInInformationalVersion=false')
    }
    & dotnet publish $project @profile -c Release -r win-x64 `
        --self-contained true -p:OpenzaWindowsContinuity=$Channel -p:OpenzaChannel=$Channel `
        -p:WindowsAppSDKSelfContained=true -o $layout
    if ($LASTEXITCODE -ne 0) { throw "Desktop publish failed ($LASTEXITCODE)." }

    # The command line is published beside the app so the package holds one copy of the runtime.
    $cliLayout = Join-Path $build 'cli'
    & dotnet publish $cliProject @profile -c Release -r win-x64 `
        --self-contained true -p:OpenzaWindowsContinuity=$Channel -p:OpenzaChannel=$Channel `
        -p:WindowsAppSDKSelfContained=true -o $cliLayout
    if ($LASTEXITCODE -ne 0) { throw "CLI publish failed ($LASTEXITCODE)." }
    foreach ($file in @(Get-ChildItem -LiteralPath $cliLayout -Recurse -File -Force)) {
        # Substring, not GetRelativePath: this script also has to run in Windows PowerShell.
        $target = Join-Path $layout $file.FullName.Substring((Get-Item -LiteralPath $cliLayout).FullName.Length + 1)
        if (-not (Test-Path -LiteralPath $target)) {
            New-Item -ItemType Directory -Path (Split-Path $target -Parent) -Force | Out-Null
            Copy-Item -LiteralPath $file.FullName -Destination $target
        }
        elseif ((Get-FileHash -LiteralPath $target).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash) {
            throw "The app and the command line publish different copies of $($file.Name)."
        }
    }
    # Native debugging symbols from the drawing libraries (about 100 MB); Openza's own stay.
    Get-ChildItem -LiteralPath $layout -Recurse -Filter '*.pdb' |
        Where-Object { $_.Name -notlike 'Openza.*' -and $_.Name -cne 'openza.pdb' } | Remove-Item

    if ($Channel -ceq 'Production' -and
        (!(Test-Path (Join-Path $layout '.openza-channel')) -or
         (Get-Content (Join-Path $layout '.openza-channel') -Raw).Trim() -cne 'Production')) {
        throw 'Production publish is missing its matching channel marker.'
    }
    Copy-Item (Join-Path $repo "packaging/windows/Package.$Channel.appxmanifest") (Join-Path $layout 'AppxManifest.xml')
    Copy-Item (Join-Path $repo 'src/Openza.Tasks/Assets') (Join-Path $layout 'Assets') -Recurse
    # Without a resource index Windows only finds the plain logo file and draws it on a square in
    # the accent colour on the taskbar. The index makes it find the unplated (no square) images.
    # The light taskbar asks for its own "lightunplated" names; the same transparent art suits both.
    $assets = Join-Path $layout 'Assets'
    foreach ($image in @(Get-ChildItem -LiteralPath $assets -Filter '*_altform-unplated.png')) {
        Copy-Item $image.FullName (Join-Path $assets ($image.Name -replace '_altform-unplated', '_altform-lightunplated'))
    }
    $resourceIndex = Join-Path $layout 'resources.pri'
    if (Test-Path -LiteralPath $resourceIndex) { throw 'The publish output already has a resources.pri; merge it instead of replacing it.' }
    # Index only the manifest's images, not the libraries published beside them.
    $priRoot = Join-Path $build 'pri'
    New-Item -ItemType Directory -Path $priRoot | Out-Null
    Copy-Item $assets (Join-Path $priRoot 'Assets') -Recurse
    Copy-Item (Join-Path $layout 'AppxManifest.xml') $priRoot
    $priConfig = Join-Path $build 'priconfig.xml'
    & $makepri createconfig /cf $priConfig /dq en-US /o
    if ($LASTEXITCODE -ne 0) { throw "MakePri configuration failed ($LASTEXITCODE)." }
    [xml]$config = Get-Content $priConfig -Raw
    # One index file: the default configuration splits scales and languages into extra ones.
    $split = $config.resources.SelectSingleNode('packaging')
    if ($split) { [void]$config.resources.RemoveChild($split) }
    $config.Save($priConfig)
    & $makepri new /pr $priRoot /cf $priConfig /mn (Join-Path $priRoot 'AppxManifest.xml') /of $resourceIndex /o
    if ($LASTEXITCODE -ne 0) { throw "MakePri indexing failed ($LASTEXITCODE)." }
    $priDump = Join-Path $build 'resources.pri.xml'
    & $makepri dump /if $resourceIndex /of $priDump /o
    if ($LASTEXITCODE -ne 0) { throw "MakePri dump failed ($LASTEXITCODE)." }
    $indexed = Get-Content $priDump -Raw
    foreach ($form in @('UNPLATED', 'LIGHTUNPLATED')) {
        if ($indexed -notmatch "ALTFORM-$form\b") { throw "resources.pri is missing the $form taskbar icons." }
    }

    foreach ($file in @('Openza.Tasks.Desktop.exe', 'coreclr.dll', 'Microsoft.WindowsAppRuntime.dll')) {
        if (-not (Test-Path (Join-Path $layout $file))) { throw "Self-contained publish is missing $file." }
    }
    foreach ($file in @('openza.exe', 'openza.dll', 'openza.deps.json', 'openza.runtimeconfig.json')) {
        if (-not (Test-Path (Join-Path $layout $file))) { throw "Self-contained CLI publish is missing $file." }
    }

    [xml]$manifest = Get-Content (Join-Path $layout 'AppxManifest.xml') -Raw
    $version = $manifest.Package.Identity.Version
    $package = Join-Path $build "Openza.Tasks.Desktop_${version}_x64.msix"
    & $makeappx pack /d $layout /p $package /o
    if ($LASTEXITCODE -ne 0) { throw "MSIX packing failed ($LASTEXITCODE)." }

    if ($CertificatePath) {
        $passwordPointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($CertificatePassword)
        try {
            $password = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($passwordPointer)
            & $signtool sign /fd SHA256 /f $CertificatePath /p $password $package
            if ($LASTEXITCODE -ne 0) { throw "MSIX signing failed ($LASTEXITCODE)." }
        }
        finally {
            $password = $null
            [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($passwordPointer)
        }
        & $signtool verify /pa $package
        if ($LASTEXITCODE -ne 0) { throw "MSIX signature verification failed ($LASTEXITCODE)." }
    }
    Write-Output "MSIX: $package"
}
finally {
    Pop-Location
}
