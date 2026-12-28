[CmdletBinding()]
param(
    [ValidateSet('x64', 'ARM64')] [string] $Platform = 'x64',
    [string] $OutputDirectory = 'artifacts/portable'
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
. (Join-Path $PSScriptRoot 'package-content.ps1')
function Fail([string] $Message) { throw "Portable verification failed: $Message" }

$version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props') -Raw)).Project.PropertyGroup.AsukaVersion
if ($version -cnotmatch '^(0|[1-9][0-9]{0,4})(\.(0|[1-9][0-9]{0,4})){3}$') { Fail 'Invalid AsukaVersion' }
$arch = $Platform.ToLowerInvariant()
$destination = [IO.Path]::GetFullPath($OutputDirectory, $root)
$archive = Join-Path $destination "Asuka-v$version-windows-$arch-portable.zip"
if (Test-Path -LiteralPath $archive) { throw "Refusing to overwrite $archive" }
$stage = Join-Path $root "artifacts/portable/runs/$([guid]::NewGuid().ToString('N').Substring(0,12))"
$publish = Join-Path $stage 'app'
$zip = Join-Path $stage 'portable.zip'
$project = Join-Path $root 'src/Asuka.App/Asuka.App.csproj'
$arguments = @(
    'publish', $project, '-c', 'Release', "-p:Platform=$Platform", '-p:WindowsPackageType=None',
    '-p:WindowsAppSDKSelfContained=true', '-p:SelfContained=true', '-p:GenerateAppxPackageOnBuild=false',
    '-p:DebugType=None', '-p:DebugSymbols=false', '-nodeReuse:false', '-o', $publish
)
& dotnet @arguments
if ($LASTEXITCODE -ne 0) { Fail 'dotnet publish failed' }
Copy-Item -LiteralPath (Join-Path $root 'scripts/release/README-Portable.txt') -Destination $publish
[IO.Compression.ZipFile]::CreateFromDirectory($publish, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)

$entries = Get-PackageEntries $zip
$required = @(
    'Asuka.exe', 'Asuka.dll', 'Asuka.deps.json', 'Asuka.runtimeconfig.json', 'Asuka.Mcp.dll',
    'Asuka.Core.dll', 'Asuka.Protocols.dll', 'Asuka.pri', 'Microsoft.UI.Xaml.dll', 'Microsoft.UI.Xaml.Controls.pri',
    'Microsoft.WindowsAppRuntime.dll', 'Microsoft.WindowsAppRuntime.pri', 'e_sqlite3.dll',
    'coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll', 'System.Private.CoreLib.dll',
    'Assets/Akame.png', 'README-Portable.txt', 'LICENSE'
)
$required += Get-ChildItem (Split-Path $project) -Filter '*.xaml' -File | ForEach-Object { "$($_.BaseName).xbf" }
$required += Get-ChildItem (Join-Path $root 'licenses') -File | ForEach-Object { "licenses/$($_.Name)" }
foreach ($file in $required) {
    if ($entries -notcontains $file) { Fail "Missing $file" }
}
if ($entries -match '(?i)\.(pfx|p12|key|pdb|msix|sqlite3)$|(^|/)(settings\.json|startup\.json|mcp\.dat)$') {
    Fail 'Unexpected signing, debug, installer or user data in the archive'
}
$config = (Read-ZipEntryText $zip 'Asuka.runtimeconfig.json' | ConvertFrom-Json).runtimeOptions
if ($config.framework -or $config.frameworks -or 'Microsoft.NETCore.App' -notin $config.includedFrameworks.name -or
    'Microsoft.AspNetCore.App' -notin $config.includedFrameworks.name) { Fail 'Missing embedded .NET runtimes' }
$machine = if ($arch -eq 'x64') { 0x8664 } else { 0xAA64 }
foreach ($file in 'Asuka.exe', 'coreclr.dll', 'e_sqlite3.dll') {
    $reader = [IO.BinaryReader]::new([IO.File]::OpenRead((Join-Path $publish $file)))
    try {
        $reader.BaseStream.Position = 0x3c
        $reader.BaseStream.Position = $reader.ReadUInt32()
        if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne $machine) { Fail "Wrong architecture for $file" }
    } finally { $reader.Dispose() }
}
Test-PackagedWinRT $zip $version
Test-PackagedSilkDecoder $zip
Test-PackagedShowcase $zip
[IO.Directory]::CreateDirectory($destination) | Out-Null
[IO.File]::Move($zip, $archive)
[pscustomobject]@{ Archive = $archive; Sha256 = (Get-FileHash -LiteralPath $archive).Hash; Platform = $Platform; Version = $version }
