# Builds ZandFuse and packs it into one installer: dist\ZandFuse-Setup.exe
# Needs the .NET 10 SDK. Pass its dotnet.exe if it is not on PATH.
# -Version and -UpdateFeed are for test builds of the updater.
param([string]$Dotnet = 'dotnet', [string]$Work = (Join-Path $env:TEMP 'ZandFuse-build'), [string]$Out = (Join-Path $PSScriptRoot 'dist'), [string]$Version, [string]$UpdateFeed)
$ErrorActionPreference = 'Stop'
$stage = Join-Path $Work ('stage-' + (Get-Date -Format yyyyMMddHHmmss))
New-Item -ItemType Directory -Force $stage, $Out | Out-Null
if (-not $Version) { $Version = ([xml](Get-Content (Join-Path $PSScriptRoot 'Directory.Build.props') -Raw)).SelectSingleNode('//Version').InnerText }
$extra = @("-p:Version=$Version")
if ($UpdateFeed) { $extra += "-p:UpdateFeed=$UpdateFeed" }

# The app and the service share one folder and one copy of .NET.
foreach ($project in 'ZandFuse.Service', 'ZandFuse.App') {
    & $Dotnet publish (Join-Path $PSScriptRoot "src\$project\$project.csproj") -c Release -v quiet -o $stage @extra
    if ($LASTEXITCODE -ne 0) { throw "$project did not build" }
}
Get-ChildItem $stage -Recurse -Include *.pdb, *.lib, *.exp | Remove-Item

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$setup = Join-Path $PSScriptRoot 'setup'
$common = @('/nologo', '/target:winexe', '/platform:x64', '/optimize+', "/win32icon:$PSScriptRoot\src\ZandFuse.App\Assets\ZandFuse.ico", "/win32manifest:$setup\setup.manifest",
    '/r:System.dll', '/r:System.Core.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll', '/r:System.IO.Compression.dll', '/r:System.IO.Compression.FileSystem.dll', '/r:Microsoft.CSharp.dll')
$info = "$stage.cs"
"[assembly: System.Reflection.AssemblyVersion(""$Version.0"")] [assembly: System.Reflection.AssemblyFileVersion(""$Version.0"")] internal static class BuildInfo { public const string Version = ""$Version""; }" | Set-Content $info -Encoding UTF8
& $csc @common "/out:$stage\Uninstall.exe" "$setup\Setup.cs" $info
if ($LASTEXITCODE -ne 0) { throw 'The uninstaller did not build' }

Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = "$stage.zip"
[IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, 'Optimal', $false)
& $csc @common "/resource:$zip,payload.zip" "/out:$Out\ZandFuse-Setup.exe" "$setup\Setup.cs" $info
if ($LASTEXITCODE -ne 0) { throw 'The installer did not build' }
'{0:0} MB installed, {1:0} MB installer: {2}' -f ((Get-ChildItem $stage -Recurse -File | Measure-Object Length -Sum).Sum / 1MB), ((Get-Item "$Out\ZandFuse-Setup.exe").Length / 1MB), "$Out\ZandFuse-Setup.exe"
"stage: $stage"
