# Makes the Microsoft Store package: dist\DubDeck-Store-<version>.msix. The Store signs it after the upload.
# -Name, -Publisher and -Shown: Partner Center, page "Product identity". Without them the package is only good for a test on this PC.
#   powershell -ExecutionPolicy Bypass -File installer\store\build.ps1 -Name 12345Me.DubDeck -Publisher "CN=..." -Shown "Me"
param([string]$Name = 'DubDeck.Test', [string]$Publisher = 'CN=DubDeck Test', [string]$Shown = 'DubDeck Test',
      [string]$Dotnet = "$env:USERPROFILE\.dotnet10\dotnet.exe")
$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
$here = $PSScriptRoot; $root = (Resolve-Path "$here\..\..").Path; $dist = "$root\dist"; $tools = "$dist\tools"
$version = ([xml](Get-Content "$root\Directory.Build.props")).Project.PropertyGroup.Version
if (!(Test-Path $Dotnet)) { $Dotnet = 'dotnet' }
function Invoke-Tool([string]$exe, [string[]]$with) { & $exe @with | Out-Host; if ($LASTEXITCODE) { throw "$exe failed ($LASTEXITCODE)" } }

# Tools, once: Microsoft's packing tools from NuGet, and a small C++ compiler
$sdk = "$tools\sdk\bin\10.0.28000.0\x64"
if (!(Test-Path "$sdk\makeappx.exe")) {
  New-Item -ItemType Directory -Force "$tools\sdk" | Out-Null
  Invoke-WebRequest https://api.nuget.org/v3-flatcontainer/microsoft.windows.sdk.buildtools/10.0.28000.3231/microsoft.windows.sdk.buildtools.10.0.28000.3231.nupkg -OutFile "$tools\sdk.zip" -UseBasicParsing
  if ((Get-FileHash "$tools\sdk.zip" -Algorithm SHA256).Hash -ne '8A4264AE5B6294FBE74718F954FE276A5EE88C0DF2B2483A6E5F53CE2BE963D0') { throw 'The packing tools are not the expected file' }
  Expand-Archive "$tools\sdk.zip" "$tools\sdk" -Force; Remove-Item "$tools\sdk.zip"
}
$py = "$tools\zig\Scripts\python.exe"
if (!(Test-Path "$tools\zig\Lib\site-packages\ziglang")) { Invoke-Tool python @('-m', 'venv', "$tools\zig"); [IO.File]::WriteAllText("$tools\zig.txt", 'ziglang==0.17.1 --hash=sha256:69c3dfc3aff6a297ec4017aa904782c0e450eb988982d7f675d83edce27526fb'); Invoke-Tool $py @('-m', 'pip', 'install', '-q', '--require-hashes', '--only-binary', ':all:', '-r', "$tools\zig.txt") }

$out = "$dist\store-$version"
if (Test-Path $out) { Remove-Item -Recurse -Force $out }
Invoke-Tool $Dotnet @('publish', "$root\src\DubDeck.App", '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-o', $out, '-v', 'q', '--nologo')
Remove-Item "$out\createdump.exe" -ErrorAction SilentlyContinue # crash dumps for developers
Push-Location $here # no folder names of this PC in the file
try { Invoke-Tool $py @('-m', 'ziglang', 'c++', '-target', 'x86_64-windows-gnu', '-shared', '-Os', '-s', '-Wall', '-fno-exceptions', '-fno-rtti', '-DUNICODE', 'menu.cpp', '-o', "$out\DubDeckMenu.dll", '-lole32', '-lshlwapi', '-lshell32', '-luser32', '-luuid') } finally { Pop-Location }
Remove-Item "$out\*.lib", "$out\DubDeckMenu.pdb" -ErrorAction SilentlyContinue # by-products of the compiler
Copy-Item "$here\Assets" "$out\Assets" -Recurse
$x = [IO.File]::ReadAllText("$here\AppxManifest.xml")
foreach ($p in @{ NAME = $Name; PUBLISHER = $Publisher; SHOWN = $Shown; VERSION = "$version.0" }.GetEnumerator()) { $x = $x.Replace("@$($p.Key)@", [Security.SecurityElement]::Escape($p.Value)) }
[IO.File]::WriteAllText("$out\AppxManifest.xml", $x)
$pri = "$dist\priconfig.xml"
Invoke-Tool "$sdk\makepri.exe" @('createconfig', '/cf', $pri, '/dq', 'en-US', '/o')
$c = [xml](Get-Content $pri); [void]$c.resources.RemoveChild($c.resources.packaging); $c.Save($pri) # one list, not one per screen scale
# only the pictures belong in the resource list, not the whole program
Push-Location $out
try { New-Item -ItemType Directory "$dist\pri-in" -Force | Out-Null; Copy-Item Assets "$dist\pri-in" -Recurse -Force; Invoke-Tool "$sdk\makepri.exe" @('new', '/pr', "$dist\pri-in", '/cf', $pri, '/mn', "$out\AppxManifest.xml", '/of', "$out\resources.pri", '/o') } finally { Pop-Location; Remove-Item -Recurse -Force "$dist\pri-in", $pri }
Invoke-Tool "$sdk\makeappx.exe" @('pack', '/d', $out, '/p', "$dist\DubDeck-Store-$version.msix", '/o')
Get-Item "$dist\DubDeck-Store-$version.msix" | Select-Object FullName, Length
