#Requires -RunAsAdministrator
<#
  Installeert of werkt VM portal bij op Windows Server 2025 met IIS.
  Eerste keer:  .\3-installeren.ps1 -HostName vmportal.example.com -TlsThumbprint <thumbprint>
  Bijwerken:    .\3-installeren.ps1 -HostName vmportal.example.com -TlsThumbprint <thumbprint>   (instellingen en rechten blijven staan)
#>
param(
    [Parameter(Mandatory)][string]$HostName,
    [Parameter(Mandatory)][string]$TlsThumbprint,
    [string]$SiteName = 'VmPortal',
    [string]$InstallPath = 'C:\inetpub\VmPortal'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$publish = Join-Path $root 'publish'
$data = Join-Path $env:ProgramData 'VmPortal'
$TlsThumbprint = ($TlsThumbprint -replace '[^0-9A-Fa-f]', '').ToUpperInvariant()

if (-not (Test-Path (Join-Path $publish 'VmPortal.dll'))) { throw "Map 'publish' ontbreekt. Voer eerst 2-bouwen.ps1 uit." }
if (-not (Test-Path "Cert:\LocalMachine\My\$TlsThumbprint")) { throw "Het TLS-certificaat $TlsThumbprint staat niet in LocalMachine\My." }

Write-Host '1. IIS-onderdelen'
Install-WindowsFeature Web-Server, Web-WebSockets, Web-Mgmt-Console | Out-Null
Import-Module WebAdministration
if (-not (Get-WebGlobalModule -Name AspNetCoreModuleV2)) {
    throw 'De ASP.NET Core 10 Hosting Bundle ontbreekt. Installeer die (dotnet.microsoft.com), voer "iisreset" uit en start dit script opnieuw.'
}
$dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
if (-not ((& $dotnet --list-runtimes) -match '^Microsoft\.AspNetCore\.App 10\.')) { throw 'ASP.NET Core 10 is niet geïnstalleerd.' }

Write-Host '2. App pool'
if (-not (Test-Path "IIS:\AppPools\$SiteName")) { New-WebAppPool -Name $SiteName | Out-Null }
$pool = "IIS:\AppPools\$SiteName"
Set-ItemProperty $pool managedRuntimeVersion ''
Set-ItemProperty $pool startMode AlwaysRunning
Set-ItemProperty $pool processModel.idleTimeout ([TimeSpan]::Zero)
Set-ItemProperty $pool recycling.periodicRestart.time ([TimeSpan]::Zero)
Set-ItemProperty $pool processModel.maxProcesses 1
# Nooit twee processen tegelijk: ze delen één rechtenbestand.
Set-ItemProperty $pool recycling.disallowOverlappingRotation $true

Write-Host '3. Bestanden'
if ((Get-WebAppPoolState $SiteName).Value -ne 'Stopped') {
    Stop-WebAppPool $SiteName
    for ($i = 0; $i -lt 30 -and (Get-WebAppPoolState $SiteName).Value -ne 'Stopped'; $i++) { Start-Sleep 1 }
    Start-Sleep 2
}
New-Item $InstallPath, $data -ItemType Directory -Force | Out-Null
robocopy $publish $InstallPath /MIR /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { throw 'Kopiëren is mislukt.' }
# Alleen beheerders, SYSTEM en de app pool mogen bij instellingen, rechten en geheimen.
# S-1-5-32-544 = Administrators, S-1-5-18 = SYSTEM (werkt in elke taal).
icacls $data /inheritance:r /grant '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-18:(OI)(CI)F' "IIS AppPool\${SiteName}:(OI)(CI)M" | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Rechten op de datamap konden niet worden gezet.' }

Write-Host '4. Website'
if (-not (Get-Website -Name $SiteName)) {
    New-Website -Name $SiteName -PhysicalPath $InstallPath -ApplicationPool $SiteName -HostHeader $HostName -Port 443 -Ssl -SslFlags 1 | Out-Null
}
$binding = Get-WebBinding -Name $SiteName -Protocol https -HostHeader $HostName
if (-not $binding) { throw "De website heeft geen https-binding voor $HostName." }
if ($binding.certificateHash -ne $TlsThumbprint) { $binding.AddSslCertificate($TlsThumbprint, 'My') }

Write-Host '5. Instellingen'
$config = Join-Path $data 'portal.json'
if (-not (Test-Path $config)) {
    (Get-Content (Join-Path $root 'portal.voorbeeld.json') -Raw).Replace('vmportal.voorbeeld.nl', $HostName) | Set-Content $config -Encoding utf8
    Write-Host "Vul nu $config in en sla het op." -ForegroundColor Yellow
    Start-Process notepad.exe $config -Wait
}
if (-not (Test-Path (Join-Path $data 'secrets.json'))) {
    & $dotnet (Join-Path $InstallPath 'VmPortal.dll') set-secret Proxmox:Password
    if ($LASTEXITCODE -ne 0) { throw 'Het Proxmox-wachtwoord is niet opgeslagen.' }
    if (-not (Get-Content $config -Raw | ConvertFrom-Json).Entra.CertificateThumbprint) {
        & $dotnet (Join-Path $InstallPath 'VmPortal.dll') set-secret Entra:ClientSecret
        if ($LASTEXITCODE -ne 0) { throw 'Het client secret is niet opgeslagen.' }
    }
}

Write-Host '6. Starten'
Start-WebAppPool $SiteName
Start-Website $SiteName
Start-Sleep 3
try {
    # Via dit adres op de server zelf, ook als DNS nog niet klaar is.
    $answer = & curl.exe --silent --show-error --fail --ssl-no-revoke --resolve "${HostName}:443:127.0.0.1" "https://$HostName/health"
    if ($answer -ne 'ok') { throw "Onverwacht antwoord: $answer" }
    Write-Host "Klaar. Open https://$HostName" -ForegroundColor Green
} catch {
    Write-Warning "De portal start nog niet goed: $_"
    Write-Warning 'Kijk in Logboeken > Windows-logboeken > Toepassing (bron: .NET Runtime of IIS AspNetCore Module V2).'
}
