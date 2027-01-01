# Packs the released portable build for the Microsoft Store (the Store signs the package itself).
# Requires the Windows SDK, which is preinstalled on the GitHub runners. Used by .github/workflows/store.yml.
param(
    [Parameter(Mandatory)][string]$AppFolder,   # folder with BrightnessControl.exe and TrayToolkit.dll
    [Parameter(Mandatory)][string]$Output,      # path of the resulting .msixbundle
    [switch]$LayoutOnly                         # only prepares the files next to the output, the SDK is not needed
)

$ErrorActionPreference = 'Stop'

$exe = (Resolve-Path (Join-Path $AppFolder 'BrightnessControl.exe')).Path
$dll = (Resolve-Path (Join-Path $AppFolder 'TrayToolkit.dll')).Path

# the last part is reserved for the Store and has to be 0
$v = [Reflection.AssemblyName]::GetAssemblyName($exe).Version
$version = '{0}.{1}.{2}.0' -f $v.Major, $v.Minor, [Math]::Max($v.Build, 0)

$Output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
$work = Join-Path (Split-Path $Output) 'store-layout'
if (Test-Path $work) { throw "$work already exists" }

$layout = Join-Path $work 'app'
$bundle = Join-Path $work 'bundle'
New-Item -ItemType Directory $layout, $bundle | Out-Null

Copy-Item $exe, $dll $layout
Copy-Item (Join-Path $PSScriptRoot 'Images') $layout -Recurse

# the same replacements Visual Studio does when it packs the project
$manifest = New-Object Xml.XmlDocument
$manifest.PreserveWhitespace = $true
$manifest.Load((Join-Path $PSScriptRoot 'Package.appxmanifest'))
$manifest.Package.Identity.Version = $version
$manifest.Package.Resources.Resource.Language = 'en-US'
$manifest.Package.Applications.Application.Executable = 'BrightnessControl.exe'
$manifest.Package.Applications.Application.EntryPoint = 'Windows.FullTrustApplication'
foreach ($family in $manifest.Package.Dependencies.TargetDeviceFamily) {
    $family.MinVersion = '10.0.17134.0'
    $family.MaxVersionTested = '10.0.18362.0'
}
$manifest.Save((Join-Path $layout 'AppxManifest.xml'))

if ($LayoutOnly) { return }

$sdk = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\10.*\x64\makeappx.exe" |
    Sort-Object { [version]$_.Directory.Parent.Name } | Select-Object -Last 1
if (!$sdk) { throw 'Windows SDK was not found' }

function Invoke-SdkTool([string]$name) {
    & (Join-Path $sdk.DirectoryName $name) @args | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "$name failed ($LASTEXITCODE)" }
}

# index of the images by their scale and size
$config = Join-Path $work 'priconfig.xml'
Invoke-SdkTool makepri.exe createconfig /cf $config /dq en-US /o

# all the resources stay in one file, by default they are split into several packages
$xml = New-Object Xml.XmlDocument
$xml.Load($config)
$packaging = $xml.SelectSingleNode('/resources/packaging')
if ($packaging) { $packaging.ParentNode.RemoveChild($packaging) | Out-Null }
$xml.Save($config)

Invoke-SdkTool makepri.exe new /pr $layout /cf $config /mn (Join-Path $layout 'AppxManifest.xml') /of (Join-Path $layout 'resources.pri') /o

# the app has been published as a bundle, the Store doesn't accept a plain package any more
# (.msix inside the bundle is refused for the oldest supported Windows)
Invoke-SdkTool makeappx.exe pack /d $layout /p (Join-Path $bundle 'BrightnessControl.appx') /o
Invoke-SdkTool makeappx.exe bundle /d $bundle /bv $version /p $Output /o
