<#
  Update helper of VM portal. Started as SYSTEM by the scheduled task 'VM portal update' when the portal has left a request.
  Security: the request only names a version. Where to download from, what to replace and how to check it comes from
  config.json, which the portal cannot change. The new program runs with the limited rights of the app pool. This helper
  is never replaced by an update; only 3-install.ps1 does that.
#>
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
$config = Get-Content (Join-Path $PSScriptRoot 'config.json') -Raw | ConvertFrom-Json
$request = Join-Path $PSScriptRoot 'request\request.json'
$work = Join-Path $PSScriptRoot 'work'
$backup = Join-Path $PSScriptRoot 'backup'
$appcmd = Join-Path $env:SystemRoot 'System32\inetsrv\appcmd.exe'
$from = $null; $to = $null; $by = $null; $swapped = $false

# Messages are in Dutch, like all texts the portal stores; the portal translates them.
function Set-Status([string]$State, [string]$Step, [string]$Message, [bool]$RunInstaller = $false) {
    $json = @{ state = $State; step = $Step; message = $Message; from = $from; to = $to; by = $by; runInstaller = $RunInstaller; time = [DateTime]::UtcNow.ToString('o') } | ConvertTo-Json
    $tmp = Join-Path $PSScriptRoot 'status.tmp'
    [IO.File]::WriteAllText($tmp, $json)
    Move-Item $tmp (Join-Path $PSScriptRoot 'status.json') -Force
}
function Get-DllVersion([string]$Folder) {
    $v = [Version][Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $Folder 'VmPortal.dll')).FileVersion
    '{0}.{1}.{2}' -f $v.Major, $v.Minor, $v.Build
}
function Stop-Pool {
    & $appcmd stop apppool "/apppool.name:$($config.SiteName)" | Out-Null
    for ($i = 0; $i -lt 60; $i++) {
        if ((& $appcmd list apppool "$($config.SiteName)" /text:state) -eq 'Stopped' -and -not (& $appcmd list wp "/apppool.name:$($config.SiteName)")) { return }
        Start-Sleep 1
    }
    throw 'De portal kon niet worden gestopt.'
}
function Start-Pool { & $appcmd start apppool "/apppool.name:$($config.SiteName)" | Out-Null }
function Copy-Program([string]$Source) {
    robocopy $Source $config.InstallPath /MIR /R:10 /W:2 /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw 'De bestanden konden niet worden vervangen.' }
}
function Test-Portal {
    for ($i = 0; $i -lt 20; $i++) {
        $answer = & curl.exe --silent --fail --max-time 15 --ssl-no-revoke --resolve "$($config.HostName):443:127.0.0.1" "https://$($config.HostName)/health"
        if ($answer -eq 'ok') { return $true }
        Start-Sleep 2
    }
    return $false
}

try {
    $from = Get-DllVersion $config.InstallPath
    $item = Get-Item $request
    if ($item.Length -gt 4096) { Remove-Item $request -Force; throw 'Ongeldig updateverzoek.' }
    $ask = [IO.File]::ReadAllText($request) | ConvertFrom-Json
    Remove-Item $request -Force
    if ("$($ask.version)" -notmatch '^\d{1,5}\.\d{1,5}\.\d{1,5}\z') { throw 'Ongeldig updateverzoek.' }
    $to = "$($ask.version)"
    $by = ("$($ask.by)" -replace '[^\w@.+ -]', '')
    if ([DateTime]::UtcNow - $item.LastWriteTimeUtc -gt [TimeSpan]::FromMinutes(30)) { throw 'Het updateverzoek is verlopen. Probeer het opnieuw.' }
    if ([Version]$to -le [Version]$from) { throw 'Deze versie is niet nieuwer dan de huidige.' }

    Set-Status 'running' 'download' $null
    $release = Invoke-RestMethod $config.ApiUrl -Headers @{ 'User-Agent' = 'VM-portal-updater'; Accept = 'application/vnd.github+json' } -TimeoutSec 60
    if ($release.tag_name -ne "v$to") { throw 'De nieuwste versie op GitHub is intussen een andere. Controleer opnieuw op updates.' }
    $asset = @($release.assets | Where-Object name -eq "VmPortal-$to.zip")[0]
    if (-not $asset -or -not "$($asset.browser_download_url)".StartsWith($config.DownloadPrefix, [StringComparison]::OrdinalIgnoreCase)) { throw 'De release bevat geen geldig updatepakket.' }
    if (Test-Path $work) { Remove-Item $work -Recurse -Force }
    New-Item $work, $backup -ItemType Directory -Force | Out-Null
    $zip = Join-Path $work 'package.zip'
    Invoke-WebRequest $asset.browser_download_url -OutFile $zip -UseBasicParsing -TimeoutSec 600 -Headers @{ 'User-Agent' = 'VM-portal-updater' }

    Set-Status 'running' 'verify' $null
    if ("$($asset.digest)" -notmatch '^sha256:([0-9a-fA-F]{64})\z') { throw 'GitHub geeft geen controlegetal voor dit pakket. Er is niets gewijzigd.' }
    if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne $Matches[1]) { throw 'Het gedownloade pakket is beschadigd of gewijzigd. Er is niets gewijzigd.' }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, (Join-Path $work 'package'))
    $new = Join-Path $work "package\VmPortal-$to\publish"
    if (-not (Test-Path (Join-Path $new 'VmPortal.dll')) -or (Get-DllVersion $new) -ne $to) { throw 'De release bevat geen geldig updatepakket.' }
    $newHelper = Join-Path $work "package\VmPortal-$to\scripts\update.ps1"
    $helperChanged = (Test-Path $newHelper) -and (Get-FileHash $newHelper).Hash -ne (Get-FileHash $PSCommandPath).Hash

    Set-Status 'running' 'install' $null
    $old = Join-Path $backup $from
    if (Test-Path $old) { Remove-Item $old -Recurse -Force }
    robocopy $config.InstallPath $old /MIR /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw 'De back-up van de huidige versie is mislukt. Er is niets gewijzigd.' }
    $swapped = $true
    Stop-Pool
    Copy-Program $new
    Start-Pool

    Set-Status 'running' 'check' $null
    if (-not (Test-Portal)) { throw 'De nieuwe versie start niet.' }
    Set-Status 'ok' 'done' $null $helperChanged
    Get-ChildItem $backup -Directory | Sort-Object LastWriteTime -Descending | Select-Object -Skip 3 | Remove-Item -Recurse -Force
} catch {
    $reason = "$($_.Exception.Message)"
    if ($swapped) {
        try {
            Stop-Pool
            Copy-Program (Join-Path $backup $from)
            Start-Pool
            if (Test-Portal) { $reason += ' De vorige versie is teruggezet.' } else { $reason += ' Ook de vorige versie start niet. Kijk op de server.' }
        } catch { Start-Pool; $reason += ' Terugzetten is mislukt. Kijk op de server.' }
    }
    Set-Status 'failed' 'done' $reason
} finally {
    if (Test-Path $request) { Remove-Item $request -Force -ErrorAction SilentlyContinue }
    if (Test-Path $work) { Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue }
}
