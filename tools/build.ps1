#requires -Version 5.1
[CmdletBinding()]
param(
    [string]$GameBin = $env:COSMOTEER_BIN,
    [string]$LoaderDir = $env:COSMOTEER_LOADER_DIR
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$projectRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$msbuildProps = @()
$prevBin = $env:COSMOTEER_BIN
$prevLoader = $env:COSMOTEER_LOADER_DIR
if (-not [string]::IsNullOrWhiteSpace($GameBin)) {
    $resolvedBin = (Resolve-Path -LiteralPath $GameBin).Path
    $msbuildProps += "-p:GameBin=$resolvedBin"
    $env:COSMOTEER_BIN = $resolvedBin
}
if (-not [string]::IsNullOrWhiteSpace($LoaderDir)) {
    $resolvedLoader = (Resolve-Path -LiteralPath $LoaderDir).Path
    $msbuildProps += "-p:LoaderDir=$resolvedLoader"
    $env:COSMOTEER_LOADER_DIR = $resolvedLoader
}

function Invoke-ModDeckDotnet([string[]]$Arguments) {
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $($Arguments -join ' ') failed with exit code $LASTEXITCODE"
    }
}

function Get-StreamSha256([System.IO.Stream]$Stream) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        return ([BitConverter]::ToString($sha.ComputeHash($Stream))).Replace('-', '')
    } finally {
        $sha.Dispose()
    }
}

Push-Location -LiteralPath $projectRoot
try {
    Invoke-ModDeckDotnet (@('build', 'ModDeck.csproj', '-c', 'Release', '-v:minimal', '-p:NuGetAudit=false') + $msbuildProps)
    foreach ($project in @('tests/Profiles/Profiles.csproj', 'tests/Options/Options.Tests.csproj', 'tests/Integration/Integration.csproj')) {
        $parameters = @('run', '--project', $project, '-c', 'Release', '-p:NuGetAudit=false') + $msbuildProps
        $fixture = $null
        if ($project -like 'tests/Integration/*') {
            $fixture = Join-Path $projectRoot ('obj/tests/game-' + [guid]::NewGuid().ToString('N'))
            $parameters += @('--', $projectRoot, '--rootsavepath', $fixture, '--rootcachepath', $fixture)
        }
        try {
            Invoke-ModDeckDotnet $parameters
        } finally {
            if ($null -ne $fixture -and (Test-Path -LiteralPath $fixture)) {
                Remove-Item -LiteralPath $fixture -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
    }

    $dist = Join-Path $projectRoot 'dist'
    $stage = Join-Path $dist 'ModDeck'
    $archive = Join-Path $dist 'ModDeck.zip'
    $null = New-Item -ItemType Directory -Path $stage -Force
    $sources = @('mod.rules', 'bin/Release/net10.0-windows/ModDeck.dll', 'examples/moddeck.json')
    $files = foreach ($source in $sources) {
        $dest = Join-Path $stage (Split-Path -Leaf $source)
        Copy-Item -LiteralPath $source -Destination $dest -Force
        if ((Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $dest -Algorithm SHA256).Hash) {
            throw "Staged file differs from source: $dest"
        }
        $dest
    }

    if (Test-Path -LiteralPath $archive) { Remove-Item -LiteralPath $archive -Force }
    $zipOut = [System.IO.Compression.ZipFile]::Open($archive, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in $files) {
            $item = Get-Item -LiteralPath $file
            [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $zipOut, $item.FullName, $item.Name, [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
        }
    } finally {
        $zipOut.Dispose()
    }

    $zip = [System.IO.Compression.ZipFile]::OpenRead($archive)
    try {
        if ($zip.Entries.Count -ne $files.Count) { throw 'Unexpected ZIP entry count' }
        foreach ($file in $files) {
            $item = Get-Item -LiteralPath $file
            $entry = $zip.GetEntry($item.Name)
            if ($null -eq $entry -or $entry.Length -ne $item.Length -or $item.Length -eq 0) {
                throw "Missing or invalid ZIP entry: $($item.Name)"
            }
            $stream = $entry.Open()
            try { $hash = Get-StreamSha256 $stream }
            finally { $stream.Dispose() }
            if ($hash -ne (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash) { throw "ZIP digest mismatch: $($item.Name)" }
            Write-Host "Verified $($item.Name)  $($item.Length) bytes  $hash"
        }
    } finally {
        $zip.Dispose()
    }

    $version = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $stage 'ModDeck.dll')).Version.ToString(3)
    $pkgHash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
    foreach ($name in @("ModDeck-$version.zip", "ModDeck-$version-阡陌.zip")) {
        $release = Join-Path $dist $name
        Copy-Item -LiteralPath $archive -Destination $release -Force
        if ((Get-FileHash -LiteralPath $release -Algorithm SHA256).Hash -ne $pkgHash) {
            throw "Versioned package digest mismatch: $release"
        }
        Write-Host "Package $release"
    }
    Write-Host "Package $archive"
    Write-Host "SHA256  $pkgHash"
} finally {
    $env:COSMOTEER_BIN = $prevBin
    $env:COSMOTEER_LOADER_DIR = $prevLoader
    Pop-Location
}
