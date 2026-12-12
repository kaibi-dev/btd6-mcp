[CmdletBinding()]
param([string] $Python = 'python')
$ErrorActionPreference = 'Stop'
$base = & $Python -c 'import sys; print(sys._base_executable)'
if ($LASTEXITCODE -ne 0) { throw 'Install Python 3.11 or later.' }
$venv = Join-Path $PSScriptRoot '.venv'
& $base -m venv $venv
if ($LASTEXITCODE -ne 0) { throw 'Could not create virtual environment.' }
& (Join-Path $venv 'Scripts\python.exe') -m pip install -r (Join-Path $PSScriptRoot 'requirements.txt')
if ($LASTEXITCODE -ne 0) { throw 'Could not install the MCP SDK.' }
$server = Join-Path $PSScriptRoot 'agent_mcp.py'
$folder = Join-Path $PSScriptRoot '.codex'
New-Item -ItemType Directory -Force -Path $folder | Out-Null
$config = Join-Path $folder 'config.toml'
$snippet = @"
[mcp_servers.bloons_agent]
command = '$base'
args = ['$server']
tool_timeout_sec = 90
"@
if (!(Test-Path -LiteralPath $config)) {
    Set-Content -LiteralPath $config -Value $snippet -Encoding utf8
} elseif ((Get-Content -Raw -LiteralPath $config).Trim() -ne $snippet.Trim()) {
    Write-Warning 'Preserving the existing .codex/config.toml. Check the following server entry in it.'
    Write-Output $snippet
}
Write-Output "Server command is $base $server"
