# Builds the portal into the folder 'publish'. Requires the .NET 10 SDK and access to nuget.org.
# Not needed when you downloaded a release: that already contains 'publish'.
param([string]$Version)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root 'publish'
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
$project = Join-Path (Join-Path (Join-Path $root 'src') 'VmPortal') 'VmPortal.csproj'
$extra = @(); if ($Version) { $extra = @("-p:Version=$Version") }
dotnet publish $project -c Release -o $out @extra | Tee-Object -Variable log
if ($LASTEXITCODE -ne 0) { throw "The build failed.`n$(($log | Select-String ': error ' | Select-Object -Unique -First 8) -join "`n")" }
Write-Host "Done: $out" -ForegroundColor Green
