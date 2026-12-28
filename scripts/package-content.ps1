# Shared checks for MSIX and portable ZIP payloads. The caller supplies Fail.
function Get-PackageEntries([string] $PackagePath) {
    Add-Type -AssemblyName System.IO.Compression
    $archive = [System.IO.Compression.ZipFile]::OpenRead($PackagePath)
    try { return @($archive.Entries | ForEach-Object { $_.FullName }) }
    finally { $archive.Dispose() }
}

function Read-ZipEntryText([string] $PackagePath, [string] $EntryName) {
    Add-Type -AssemblyName System.IO.Compression
    $archive = [System.IO.Compression.ZipFile]::OpenRead($PackagePath)
    try {
        $entry = $archive.GetEntry($EntryName)
        if ($null -eq $entry) { Fail "'$EntryName' was not found in $PackagePath" }
        $reader = [System.IO.StreamReader]::new($entry.Open())
        try { return $reader.ReadToEnd() } finally { $reader.Dispose() }
    } finally { $archive.Dispose() }
}

function Test-PackagedWinRT([string] $PackagePath, [string] $ExpectedVersion) {
    # The self-contained SDK embeds its merged UTF-8 registration manifest in the app host.
    $hostImage = Read-ZipEntryText $PackagePath 'Asuka.exe'
    $assembly = [regex]::Match($hostImage, '(?s)<assembly manifestVersion="1\.0".*?</assembly>')
    if (!$assembly.Success) { Fail 'Asuka.exe has no embedded application manifest' }
    $xml = [xml]$assembly.Value
    if ($xml.assembly.assemblyIdentity.version -cne $ExpectedVersion) { Fail 'Asuka.exe version mismatch' }
    foreach ($class in 'Microsoft.UI.Xaml.Application', 'Microsoft.UI.Dispatching.DispatcherQueue') {
        if (!$xml.SelectSingleNode("//*[local-name()='activatableClass' and @name='$class']")) {
            Fail "Missing WinRT registration for $class in Asuka.exe"
        }
    }
}

function Test-PackagedSilkDecoder([string] $PackagePath) {
    $archive = [System.IO.Compression.ZipFile]::OpenRead($PackagePath)
    try {
        $decoder = $archive.GetEntry('media/asuka-silk-decoder.exe')
        if ($null -eq $decoder -or $decoder.Length -lt 64 -or $decoder.Length -gt 16MB) { Fail 'bundled SILK decoder is missing or invalid' }
        if ($null -eq $archive.GetEntry('media/SILK-LICENSE.txt')) { Fail 'bundled SILK license is missing' }
        $stream = $decoder.Open()
        $buffer = [System.IO.MemoryStream]::new()
        try { $stream.CopyTo($buffer); $bytes = $buffer.ToArray() }
        finally { $stream.Dispose(); $buffer.Dispose() }
        if ($bytes[0] -ne 0x4D -or $bytes[1] -ne 0x5A) { Fail 'bundled SILK decoder has no DOS header' }
        $peOffset = [BitConverter]::ToInt32($bytes, 0x3C)
        if ($peOffset -lt 64 -or $peOffset -gt $bytes.Length - 6) { Fail 'bundled SILK decoder has an invalid PE offset' }
        if ([BitConverter]::ToUInt32($bytes, $peOffset) -ne 0x4550) { Fail 'bundled SILK decoder has no PE signature' }
        # The native helper uses x64, including Windows 11 ARM64 emulation.
        if ([BitConverter]::ToUInt16($bytes, $peOffset + 4) -ne 0x8664) { Fail 'bundled SILK decoder is not the expected x64 executable' }
    } finally { $archive.Dispose() }
}

function Test-PackagedShowcase([string] $PackagePath) {
    $showcaseManifest = Read-ZipEntryText $PackagePath 'Assets/Showcase/manifest.json' | ConvertFrom-Json
    $showcaseArchive = [System.IO.Compression.ZipFile]::OpenRead($PackagePath)
    try {
        foreach ($showcaseName in @('logo.png', 'logo-spin.gif', 'voice.wav', 'voice.silk', 'notes.txt', 'SILK-SDK-LICENSE.txt')) {
            if ($null -eq $showcaseArchive.GetEntry("Assets/Showcase/$showcaseName")) { Fail "demo asset '$showcaseName' is missing" }
        }
        if ($null -eq $showcaseArchive.GetEntry('Assets/Showcase/logo-spin.webm') -and
            $null -eq $showcaseArchive.GetEntry('Assets/Showcase/logo-spin.mp4')) { Fail 'demo video is missing' }
        foreach ($showcaseProperty in $showcaseManifest.files.PSObject.Properties) {
            $showcaseEntry = $showcaseArchive.GetEntry("Assets/Showcase/$($showcaseProperty.Name)")
            if ($null -eq $showcaseEntry -or $showcaseEntry.Length -ne $showcaseProperty.Value.bytes) {
                Fail "demo asset '$($showcaseProperty.Name)' has unexpected size"
            }
            $showcaseStream = $showcaseEntry.Open()
            $showcaseHasher = [System.Security.Cryptography.SHA256]::Create()
            try { $showcaseHash = [BitConverter]::ToString($showcaseHasher.ComputeHash($showcaseStream)).Replace('-', '').ToLowerInvariant() }
            finally { $showcaseStream.Dispose(); $showcaseHasher.Dispose() }
            if ($showcaseHash -cne $showcaseProperty.Value.sha256) { Fail "demo asset '$($showcaseProperty.Name)' has unexpected content" }
        }
    } finally { $showcaseArchive.Dispose() }
}
