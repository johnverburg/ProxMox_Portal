# Builds the release package: VmPortal-<version>.zip with the program, the scripts and the manuals.
# Used by the release workflow. Requires PowerShell 7 and the .NET 10 SDK.
param([string]$Version, [string]$OutDir = 'dist')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
if (-not $Version) { $Version = ([xml](Get-Content (Join-Path $root 'src/VmPortal/VmPortal.csproj'))).Project.PropertyGroup.Version }
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid version '$Version'." }
& (Join-Path $PSScriptRoot '2-build.ps1') -Version $Version | Out-Host
$name = "VmPortal-$Version"
$stage = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid())
$folder = Join-Path $stage $name
New-Item $folder, (Join-Path $folder 'scripts'), $OutDir -ItemType Directory -Force | Out-Null
Copy-Item (Join-Path $root 'publish') $folder -Recurse
foreach ($f in '1-setup-proxmox.sh', '3-install.ps1', 'update.ps1') { Copy-Item (Join-Path $PSScriptRoot $f) (Join-Path $folder 'scripts') }
foreach ($f in 'README.md', 'README.nl.md', 'portal.example.json') { Copy-Item (Join-Path $root $f) $folder }
Copy-Item (Join-Path $root 'docs') $folder -Recurse
$zip = Join-Path (Resolve-Path $OutDir) "$name.zip"
if (Test-Path $zip) { Remove-Item $zip }
[IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip)
Remove-Item $stage -Recurse -Force
$zip
