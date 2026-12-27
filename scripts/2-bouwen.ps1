# Bouwt de portal naar de map 'publish'. Vereist: .NET 10 SDK en toegang tot nuget.org.
# Dit kan op een werkplek; de SDK hoeft niet op de server te staan.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root 'publish'
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
dotnet publish (Join-Path (Join-Path (Join-Path $root 'src') 'VmPortal') 'VmPortal.csproj') -c Release -o $out
if ($LASTEXITCODE -ne 0) { throw 'Bouwen is mislukt.' }
Write-Host "Klaar: $out" -ForegroundColor Green
