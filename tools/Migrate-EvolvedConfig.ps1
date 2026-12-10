#Requires -Version 5.1
[CmdletBinding()]
param([string]$PluginConfigDirectory = (Join-Path $env:APPDATA 'XIVLauncher\pluginConfigs'))

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $PluginConfigDirectory).ProviderPath
$oldConfig = Join-Path $root 'GatherBuddyReborn.json'
$oldData = Join-Path $root 'GatherBuddyReborn'
$newConfig = Join-Path $root 'GatherBuddyEvolved.json'
$newData = Join-Path $root 'GatherBuddyEvolved'
if ((Test-Path -LiteralPath $newConfig) -or (Test-Path -LiteralPath $newData)) {
    throw 'Evolved config or data already exists. No files were copied.'
}
if (!(Test-Path -LiteralPath $oldConfig -PathType Leaf)) {
    throw 'GatherBuddyReborn.json was not found.'
}

$config = [IO.File]::ReadAllText($oldConfig)
# Keep the JSON and its numeric values intact. Only change assembly identities in type metadata,
# including the assembly names of generic arguments such as Dictionary<ColorId, uint>.
$config = [regex]::Replace($config, '"\$type"\s*:\s*"(?:[^"\\]|\\.)*"', {
    param($match)
    return $match.Value -creplace '(,\s*)GatherBuddyReborn(?=\s*[,\]"])', '${1}GatherBuddyEvolved'
})

$staging = Join-Path $root ('.gatherbuddy-evolved-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $staging
try {
    $stagedConfig = Join-Path $staging 'config.json'
    $stagedData = Join-Path $staging 'data'
    [IO.File]::WriteAllText($stagedConfig, $config)
    if (Test-Path -LiteralPath $oldData -PathType Container) {
        Copy-Item -LiteralPath $oldData -Destination $stagedData -Recurse
        [IO.Directory]::Move($stagedData, $newData)
    }
    [IO.File]::Move($stagedConfig, $newConfig)
}
finally {
    Remove-Item -LiteralPath $staging -Recurse -Force
}
Write-Host 'Migrated Gather Buddy Evolved settings. Reborn originals are untouched.'
