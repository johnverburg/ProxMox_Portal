#Requires -RunAsAdministrator
<#
  Installs or updates VM portal on Windows Server 2025 with IIS. Run in Windows PowerShell 5.1.
  .\3-install.ps1 -HostName vmportal.example.com -TlsThumbprint <thumbprint>
  Running it again updates the program; settings, rights and the log are kept.
#>
param(
    [Parameter(Mandatory)][string]$HostName,
    [Parameter(Mandatory)][string]$TlsThumbprint,
    [string]$SiteName = 'VmPortal',
    [string]$InstallPath = 'C:\inetpub\VmPortal',
    # Leave out the update button's helper. The portal then only reports that a new version exists.
    [switch]$NoUpdater
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$publish = Join-Path $root 'publish'
$data = Join-Path $env:ProgramData 'VmPortal'
$update = Join-Path $env:ProgramData 'VmPortalUpdate'
$TlsThumbprint = ($TlsThumbprint -replace '[^0-9A-Fa-f]', '').ToUpperInvariant()

if ($HostName -notmatch '^[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?$') { throw 'HostName must be a plain DNS name.' }
if (-not (Test-Path (Join-Path $publish 'VmPortal.dll'))) { throw "The folder 'publish' is missing. Download a release, or run 2-build.ps1 first." }
if (-not (Test-Path "Cert:\LocalMachine\My\$TlsThumbprint")) { throw "The TLS certificate $TlsThumbprint is not in LocalMachine\My." }

Write-Host '1. IIS components'
Install-WindowsFeature Web-Server, Web-WebSockets, Web-Mgmt-Console | Out-Null
Import-Module WebAdministration
if (-not (Get-WebGlobalModule -Name AspNetCoreModuleV2)) {
    throw 'The ASP.NET Core 10 Hosting Bundle is missing. Install it (dotnet.microsoft.com), run "iisreset" and start this script again.'
}
$dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
if (-not ((& $dotnet --list-runtimes) -match '^Microsoft\.AspNetCore\.App 10\.')) { throw 'ASP.NET Core 10 is not installed.' }

Write-Host '2. App pool'
if (-not (Test-Path "IIS:\AppPools\$SiteName")) { New-WebAppPool -Name $SiteName | Out-Null }
$pool = "IIS:\AppPools\$SiteName"
Set-ItemProperty $pool managedRuntimeVersion ''
Set-ItemProperty $pool startMode AlwaysRunning
Set-ItemProperty $pool processModel.idleTimeout ([TimeSpan]::Zero)
Set-ItemProperty $pool recycling.periodicRestart.time ([TimeSpan]::Zero)
Set-ItemProperty $pool processModel.maxProcesses 1
# Never two processes at once: they share one permissions file.
Set-ItemProperty $pool recycling.disallowOverlappingRotation $true

Write-Host '3. Files'
if ((Get-WebAppPoolState $SiteName).Value -ne 'Stopped') {
    Stop-WebAppPool $SiteName
    for ($i = 0; $i -lt 30 -and (Get-WebAppPoolState $SiteName).Value -ne 'Stopped'; $i++) { Start-Sleep 1 }
    Start-Sleep 2
}
New-Item $InstallPath, $data -ItemType Directory -Force | Out-Null
robocopy $publish $InstallPath /MIR /R:10 /W:2 /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { throw 'Copying the files failed.' }
# Only administrators, SYSTEM and the app pool may reach settings, rights and secrets.
# S-1-5-32-544 = Administrators, S-1-5-18 = SYSTEM (works in every language).
icacls $data /inheritance:r /grant '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-18:(OI)(CI)F' "IIS AppPool\${SiteName}:(OI)(CI)M" | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Setting permissions on the data folder failed.' }

Write-Host '4. Website'
if (-not (Get-Website -Name $SiteName)) {
    New-Website -Name $SiteName -PhysicalPath $InstallPath -ApplicationPool $SiteName -HostHeader $HostName -Port 443 -Ssl -SslFlags 1 | Out-Null
}
$binding = Get-WebBinding -Name $SiteName -Protocol https -HostHeader $HostName
if (-not $binding) { throw "The website has no https binding for $HostName." }
if ($binding.certificateHash -ne $TlsThumbprint) { $binding.AddSslCertificate($TlsThumbprint, 'My') }

Write-Host '5. Update helper'
$taskName = 'VM portal update'
if ($NoUpdater) {
    Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
    if (Test-Path $update) { Remove-Item $update -Recurse -Force }
} else {
    # This helper runs as SYSTEM. The portal may only read its status and drop a request file; it can
    # change neither the helper nor its settings, and it has no write access to the program folder.
    $requests = Join-Path $update 'request'
    New-Item $update -ItemType Directory -Force | Out-Null
    icacls $update /setowner '*S-1-5-32-544' | Out-Null
    icacls $update /inheritance:r /grant:r '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-18:(OI)(CI)F' "IIS AppPool\${SiteName}:(OI)(CI)RX" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Setting permissions on the update folder failed.' }
    New-Item $requests -ItemType Directory -Force | Out-Null
    icacls $requests /grant "IIS AppPool\${SiteName}:(WD)" "IIS AppPool\${SiteName}:(OI)(IO)(M)" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Setting permissions on the request folder failed.' }
    Copy-Item (Join-Path $PSScriptRoot 'update.ps1') (Join-Path $update 'update.ps1') -Force
    $settings = Join-Path $update 'config.json'
    if (-not (Test-Path $settings)) {
        @{ HostName = $HostName; SiteName = $SiteName; InstallPath = $InstallPath
           ApiUrl = 'https://api.github.com/repos/johnverburg/ProxMox_Portal/releases/latest'
           DownloadPrefix = 'https://github.com/johnverburg/ProxMox_Portal/releases/download/' } | ConvertTo-Json | Set-Content $settings -Encoding utf8
    } else {
        $c = Get-Content $settings -Raw | ConvertFrom-Json
        $c.HostName = $HostName; $c.SiteName = $SiteName; $c.InstallPath = $InstallPath
        $c | ConvertTo-Json | Set-Content $settings -Encoding utf8
    }
    $request = Join-Path $requests 'request.json'
    $script = Join-Path $update 'update.ps1'
    # Looks once a minute whether a request is waiting; PowerShell only starts when there is one.
    $action = New-ScheduledTaskAction -Execute "$env:SystemRoot\System32\cmd.exe" -Argument "/d /c if exist `"$request`" $env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$script`""
    $trigger = New-ScheduledTaskTrigger -Once -At (Get-Date).Date -RepetitionInterval (New-TimeSpan -Minutes 1)
    $options = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 30)
    $system = New-ScheduledTaskPrincipal -UserId 'S-1-5-18' -LogonType ServiceAccount -RunLevel Highest
    Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Settings $options -Principal $system -Description 'Installs a VM portal update after an administrator asked for it in the portal.' -Force | Out-Null
}

Write-Host '6. Settings'
$config = Join-Path $data 'portal.json'
if (-not (Test-Path $config)) {
    (Get-Content (Join-Path $root 'portal.example.json') -Raw).Replace('vmportal.example.com', $HostName) | Set-Content $config -Encoding utf8
    Write-Host "Fill in $config and save it." -ForegroundColor Yellow
    Start-Process notepad.exe $config -Wait
}
$settings = Get-Content $config -Raw
if ($settings -match 'FILL-IN|VUL-IN') { throw "$config still contains FILL-IN. Fill in all values and run this script again." }
$entraThumbprint = ($settings | ConvertFrom-Json).Entra.CertificateThumbprint -replace '[^0-9A-Fa-f]', ''
if ($entraThumbprint) {
    # The portal signs in to Entra ID with this certificate, so the app pool must be able to read its private key.
    try {
        if ($entraThumbprint -eq $TlsThumbprint) { Write-Warning 'Entra.CertificateThumbprint is the TLS certificate of the website. Better use a separate certificate, see README.md.' }
        $entra = Get-Item "Cert:\LocalMachine\My\$entraThumbprint"
        $key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($entra)
        if (-not $key) { throw 'the certificate has no private key on this server' }
        $keyName = if ($key -is [Security.Cryptography.RSACng]) { $key.Key.UniqueName } else { $key.CspKeyContainerInfo.UniqueKeyContainerName }
        $keyFile = 'Keys', 'RSA\MachineKeys' | ForEach-Object { Join-Path $env:ProgramData "Microsoft\Crypto\$_\$keyName" } | Where-Object { Test-Path $_ } | Select-Object -First 1
        if (-not $keyFile) { throw 'the private key is not stored on this server' }
        icacls $keyFile /grant "IIS AppPool\${SiteName}:(R)" | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'read access to the private key could not be given' }
        Write-Host '   The app pool may read the private key of the Entra certificate.'
    } catch { Write-Warning "Signing in will not work yet with the Entra certificate ${entraThumbprint}: $($_.Exception.Message). See 'Troubleshooting' in README.md." }
}
if (-not (Test-Path (Join-Path $data 'secrets.json'))) {
    & $dotnet (Join-Path $InstallPath 'VmPortal.dll') set-secret Proxmox:Password
    if ($LASTEXITCODE -ne 0) { throw 'The Proxmox password was not saved.' }
    if (-not (Get-Content $config -Raw | ConvertFrom-Json).Entra.CertificateThumbprint) {
        & $dotnet (Join-Path $InstallPath 'VmPortal.dll') set-secret Entra:ClientSecret
        if ($LASTEXITCODE -ne 0) { throw 'The client secret was not saved.' }
    }
}

Write-Host '7. Start'
Start-WebAppPool $SiteName
Start-Website $SiteName
$answer = $null
for ($i = 0; $i -lt 10 -and $answer -ne 'ok'; $i++) {
    Start-Sleep 2
    # Through this address on the server itself, so it also works before DNS is ready.
    $answer = & curl.exe --silent --fail --max-time 20 --ssl-no-revoke --resolve "${HostName}:443:127.0.0.1" "https://$HostName/health"
}
if ($answer -eq 'ok') { Write-Host "Done. Open https://$HostName" -ForegroundColor Green }
else {
    Write-Warning 'The portal does not start properly yet.'
    $ErrorActionPreference = 'Continue'
    $why = & curl.exe --silent --show-error --include --max-time 20 --ssl-no-revoke --resolve "${HostName}:443:127.0.0.1" "https://$HostName/health" 2>&1 | Where-Object { "$_" -match '^HTTP|<title>|<h3>|Config Error|curl:' }
    Write-Warning ("Answer: " + (($why | ForEach-Object { "$_" }) -join "`n"))
    Write-Warning 'Look in Event Viewer > Windows Logs > Application (source: .NET Runtime or IIS AspNetCore Module V2).'
    exit 1
}
