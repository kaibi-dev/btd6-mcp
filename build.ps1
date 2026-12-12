[CmdletBinding()]
param(
    [string] $GameDir = $env:BTD6_DIR,
    [switch] $Install
)
$ErrorActionPreference = 'Stop'
if (-not $GameDir) {
    $steam = (Get-ItemProperty -Path 'HKCU:\Software\Valve\Steam').SteamPath
    $libraries = @(Get-Content (Join-Path $steam 'steamapps\libraryfolders.vdf') | ForEach-Object {
        if ($_ -match '"path"\s+"([^"]+)"') { $Matches[1].Replace('\\','\') }
    })
    $GameDir = $libraries | ForEach-Object { Join-Path $_ 'steamapps\common\BloonsTD6' } |
        Where-Object { Test-Path -LiteralPath (Join-Path $_ 'BloonsTD6.exe') } | Select-Object -First 1
}
if (-not $GameDir) { throw 'Specify -GameDir with the path containing BloonsTD6.exe.' }
$GameDir = (Resolve-Path -LiteralPath $GameDir).Path
$project = Join-Path $PSScriptRoot 'mod\BloonsAgent.csproj'
dotnet build $project -c Release "-p:GameDir=$GameDir"
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
$dist = Join-Path $PSScriptRoot 'dist'
New-Item -ItemType Directory -Force -Path $dist | Out-Null
$dll = Join-Path $dist 'BloonsAgent.dll'
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'mod\bin\Release\net6.0\BloonsAgent.dll') -Destination $dll -Force
if ($Install) {
    if (Get-Process -Name BloonsTD6 -ErrorAction SilentlyContinue) {
        throw 'Close BTD6 before installing the new build.'
    }
    Copy-Item -LiteralPath $dll -Destination (Join-Path $GameDir 'Mods\BloonsAgent.dll') -Force
}
Get-FileHash -LiteralPath $dll
