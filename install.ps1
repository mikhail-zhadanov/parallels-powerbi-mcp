<#
Manual install from a local build: runs the installer that ships in the Claude
Code plugin (plugins/pbi-desktop/scripts/install.ps1, the only copy) with the exe
from publish\ in this folder. Takes the same parameters, for example -Port N.
See docs/DEVELOPMENT.md (Manual install).
#>
& (Join-Path $PSScriptRoot 'plugins\pbi-desktop\scripts\install.ps1') -Source $PSScriptRoot @args
exit $LASTEXITCODE
