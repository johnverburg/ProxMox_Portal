# Installs the portal on a real Windows Server with IIS, against simulated Proxmox/Entra/GitHub servers, and tests the update button.
# For a throw-away CI machine only: it changes certificates, the hosts file and IIS. Requires PowerShell 7, Node and the .NET 10 SDK.
$ErrorActionPreference = 'Stop'
if (-not $env:CI) { throw 'Only for CI.' }
$root = Split-Path $PSScriptRoot -Parent
$tmp = Join-Path $env:RUNNER_TEMP 'e2e'; $pki = Join-Path $tmp 'pki'; $dl = Join-Path $tmp 'dl'
New-Item $pki, $dl -ItemType Directory -Force | Out-Null
$name = 'vmportal.test'; $data = "$env:ProgramData\VmPortal"; $upd = "$env:ProgramData\VmPortalUpdate"
function Step($t) { Write-Host "`n== $t" -ForegroundColor Cyan; $script:step = $t }
function Run([scriptblock]$b) {
    & $b 2>&1 | ForEach-Object { "$_" } | Tee-Object -Variable lines | Out-Host
    $script:out = @($lines)
    if ($LASTEXITCODE) { throw "Exit code $LASTEXITCODE`n$(($out | Select-Object -Last 25) -join "`n")" }
}

try {
    Step 'Packages'
    $current = ([xml](Get-Content "$root/src/VmPortal/VmPortal.csproj")).Project.PropertyGroup.Version
    & "$root/scripts/package.ps1" -OutDir $tmp | Out-Null
    & "$root/scripts/package.ps1" -Version '99.0.1' -OutDir $dl | Out-Null
    # 99.0.2 is genuine but cannot start; 99.0.3 does not match its checksum.
    Expand-Archive "$dl/VmPortal-99.0.1.zip" "$tmp/x"
    & "$root/scripts/package.ps1" -Version '99.0.2' -OutDir $dl | Out-Null
    Expand-Archive "$dl/VmPortal-99.0.2.zip" "$tmp/b"
    Remove-Item "$tmp/b/VmPortal-99.0.2/publish/VmPortal.runtimeconfig.json"
    Remove-Item "$dl/VmPortal-99.0.2.zip"; [IO.Compression.ZipFile]::CreateFromDirectory("$tmp/b", "$dl/VmPortal-99.0.2.zip")
    Copy-Item "$dl/VmPortal-99.0.1.zip" "$dl/VmPortal-99.0.3.zip"

    Step 'Certificates'
    $ssl = 'C:\Program Files\Git\usr\bin\openssl.exe'
    Push-Location $pki
    foreach ($ca in 'pve', 'web') { Run { & $ssl req -x509 -newkey rsa:2048 -nodes -keyout "$ca-ca.key" -out "$ca-ca.pem" -days 5 -subj "/CN=$ca CA" -addext 'basicConstraints=critical,CA:TRUE' 2>$null } }
    foreach ($c in @(@('pve', 'pve', 'DNS:localhost'), @('web', 'web', "DNS:localhost,DNS:$name"))) {
        Set-Content ext.txt "subjectAltName=$($c[2])"
        Run { & $ssl req -newkey rsa:2048 -nodes -keyout "$($c[0]).key" -out r.csr -subj "/CN=$($c[0])" 2>$null }
        Run { & $ssl x509 -req -in r.csr -CA "$($c[1])-ca.pem" -CAkey "$($c[1])-ca.key" -CAcreateserial -days 5 -out "$($c[0]).pem" -extfile ext.txt 2>$null }
    }
    Run { & $ssl pkcs12 -export -inkey web.key -in web.pem -out web.pfx -passout pass:x }
    Pop-Location
    # The Entra certificate, made with exactly the command from README.md. The installer must give the app pool access to its key.
    $readme = Get-Content "$root/README.md" -Raw
    if ($readme -notmatch '(?m)^\$entra = (New-SelfSignedCertificate .+)$') { throw 'The certificate command is missing in README.md.' }
    $entra = powershell.exe -NoProfile -Command "($($Matches[1].Trim())).Thumbprint"
    if ("$entra" -notmatch '^[0-9A-F]{40}$') { throw "Making the Entra certificate failed: $entra" }
    $raw = [Convert]::ToBase64String((Get-Item "Cert:\LocalMachine\My\$entra").RawData, 'InsertLineBreaks')
    "-----BEGIN CERTIFICATE-----`n$raw`n-----END CERTIFICATE-----" | Set-Content "$pki/client.pem"
    Import-Certificate "$pki/web-ca.pem" -CertStoreLocation Cert:\LocalMachine\Root | Out-Null
    $tls = Import-PfxCertificate "$pki/web.pfx" -CertStoreLocation Cert:\LocalMachine\My -Password (ConvertTo-SecureString x -AsPlainText -Force)
    Add-Content "$env:SystemRoot\System32\drivers\etc\hosts" "`n127.0.0.1 $name"

    Step 'Simulated servers'
    $env:MOCK_PKI = $pki; $env:MOCK_DL = $dl; $env:MOCK_RELEASE = "$tmp/release.json"; $env:MOCK_PVE_PASSWORD = 'test-password'; $env:E2E_URL = "https://$name"
    $mock = Start-Process node "`"$PSScriptRoot/mock-servers.mjs`"" -PassThru -NoNewWindow -RedirectStandardError "$tmp/mock.log"
    Start-Sleep 3

    Step 'Hosting Bundle'
    Install-WindowsFeature Web-Server, Web-WebSockets | Out-Null
    Invoke-WebRequest https://aka.ms/dotnet/10.0/dotnet-hosting-win.exe -OutFile "$tmp/hosting.exe"
    $p = Start-Process "$tmp/hosting.exe" '/quiet /norestart' -Wait -PassThru
    if ($p.ExitCode -notin 0, 3010) { throw "Hosting Bundle: $($p.ExitCode)" }
    iisreset | Out-Null

    Step 'Settings'
    New-Item $data -ItemType Directory -Force | Out-Null
    Copy-Item "$pki/pve-ca.pem" "$data\pve-root-ca.pem"
    @{ Portal = @{ PublicUrl = "https://$name" }
       Entra = @{ TenantId = '11111111-1111-1111-1111-111111111111'; ClientId = '22222222-2222-2222-2222-222222222222'; CertificateThumbprint = $entra; UserGroupId = 'b1'; AdminGroupId = 'a1'; Authority = 'https://localhost:9443'; GraphUrl = 'https://localhost:9443' }
       Update = @{ ApiUrl = 'https://localhost:9443/release' }
       Proxmox = @{ Hosts = @('localhost'); CaCertificatePath = "$data\pve-root-ca.pem" } } | ConvertTo-Json -Depth 5 | Set-Content "$data\portal.json"
    Expand-Archive "$tmp/VmPortal-$current.zip" "$tmp/install"
    $pkg = "$tmp/install/VmPortal-$current"
    Run { 'test-password' | dotnet "$pkg/publish/VmPortal.dll" set-secret Proxmox:Password }

    Step 'Install script'
    Run { powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$pkg/scripts/3-install.ps1" -HostName $name -TlsThumbprint $tls.Thumbprint }
    Step 'Portal on IIS'
    Run { node "$PSScriptRoot/e2e-client.mjs" basic }

    Step 'Install script again (updating by hand keeps everything)'
    Run { powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$pkg/scripts/3-install.ps1" -HostName $name -TlsThumbprint $tls.Thumbprint }
    if (-not (Select-String -Path "$data\permissions.json" -Pattern 'web01' -Quiet)) { throw 'Rights were lost.' }

    $c = Get-Content "$upd\config.json" -Raw | ConvertFrom-Json
    $c.ApiUrl = 'https://localhost:9443/release'; $c.DownloadPrefix = 'https://localhost:9443/dl/'
    $c | ConvertTo-Json | Set-Content "$upd\config.json"
    function Publish($v, $hash) {
        if (-not $hash) { $hash = (Get-FileHash "$dl/VmPortal-$v.zip").Hash.ToLower() }
        @{ tag_name = "v$v"; body = 'Test'; html_url = 'https://localhost/x'; assets = @(@{ name = "VmPortal-$v.zip"; digest = "sha256:$hash"; browser_download_url = "https://localhost:9443/dl/VmPortal-$v.zip" }) } | ConvertTo-Json -Depth 5 | Set-Content "$tmp/release.json"
    }
    Step 'Update button: good release'
    Publish '99.0.1'; Run { node "$PSScriptRoot/e2e-client.mjs" update 99.0.1 ok }
    Step 'Update button: release that does not start is rolled back'
    Publish '99.0.2'; Run { node "$PSScriptRoot/e2e-client.mjs" update 99.0.2 failed }
    Step 'Update button: altered package is refused'
    Publish '99.0.3' ('0' * 64); Run { node "$PSScriptRoot/e2e-client.mjs" update 99.0.3 failed }
    # The renewal commands are taken literally from README.md, so the manual cannot drift from what works.
    function ManualCode($contains) {
        $block = [regex]::Matches($readme, '(?s)```powershell\r?\n(.*?)```') | ForEach-Object { $_.Groups[1].Value } | Where-Object { $_.Contains($contains) } | Select-Object -First 1
        if (-not $block) { throw "Not in README.md: $contains" }
        $block
    }
    function RunManual($code) {
        Set-Content "$tmp/manual.ps1" ("`$ErrorActionPreference = 'Stop'`n" + $code) -Encoding utf8BOM
        Run { powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$tmp/manual.ps1" }
        $script:manual = $out
    }
    Step 'Certificates are detected'
    Run { node "$PSScriptRoot/e2e-client.mjs" certs website $tls.Thumbprint }
    Run { node "$PSScriptRoot/e2e-client.mjs" certs entra "$entra" }
    Step 'Manual: renew the website certificate'
    Push-Location $pki
    Set-Content ext.txt "subjectAltName=DNS:$name"
    Run { & $ssl req -newkey rsa:2048 -nodes -keyout new.key -out r.csr -subj '/CN=renewed' 2>$null }
    Run { & $ssl x509 -req -in r.csr -CA web-ca.pem -CAkey web-ca.key -CAcreateserial -days 6 -out new.pem -extfile ext.txt 2>$null }
    New-Item C:\Temp -ItemType Directory -Force | Out-Null
    Run { & $ssl pkcs12 -export -inkey new.key -in new.pem -out C:\Temp\website-new.pfx -passout pass:x }
    Pop-Location
    RunManual ((ManualCode 'AddSslCertificate($new.Thumbprint').Replace('(Read-Host "Password" -AsSecureString)', '(ConvertTo-SecureString x -AsPlainText -Force)'))
    $expected = (Get-ChildItem Cert:\LocalMachine\My | Where-Object Subject -eq 'CN=renewed').Thumbprint
    $tcp = [Net.Sockets.TcpClient]::new($name, 443); $tlsStream = [Net.Security.SslStream]::new($tcp.GetStream()); $tlsStream.AuthenticateAsClient($name)
    $served = $tlsStream.RemoteCertificate.GetCertHashString(); $tcp.Close()
    if ($served -ne $expected) { throw "The website still serves $served instead of $expected" }
    Run { node "$PSScriptRoot/e2e-client.mjs" certs website $expected }

    Step 'Manual: renew the Entra certificate'
    RunManual (ManualCode 'vmportal-entra-new.cer')
    $newEntra = "$($manual | Where-Object { $_ -match '^\s*[0-9A-F]{40}\s*$' } | Select-Object -Last 1)".Trim()
    if ($newEntra -notmatch '^[0-9A-F]{40}$' -or $newEntra -eq $entra) { throw "No new thumbprint: $($manual -join ' | ')" }
    $raw = [Convert]::ToBase64String([IO.File]::ReadAllBytes("$env:USERPROFILE\Desktop\vmportal-entra-new.cer"), 'InsertLineBreaks')
    "-----BEGIN CERTIFICATE-----`n$raw`n-----END CERTIFICATE-----" | Set-Content "$pki/client.pem" # the simulated Entra now accepts only the new one
    RunManual ((ManualCode "`$thumb = '<thumbprint of the new Entra").Replace('<thumbprint of the new Entra certificate>', $newEntra))
    RunManual ((ManualCode '-DeleteKey').Replace('<thumbprint of the old Entra certificate>', $entra))
    Start-Sleep 5
    Run { node "$PSScriptRoot/e2e-client.mjs" login }
    Run { node "$PSScriptRoot/e2e-client.mjs" certs entra $newEntra }

    Step 'Manual: expiry dates'
    RunManual (ManualCode "'Website (TLS)'")
    $dates = @($manual | Where-Object { $_ -match '\d{4}-\d\d-\d\d  [0-9A-F]{40}' })
    if ($dates.Count -ne 3 -or "$dates" -notmatch $expected -or "$dates" -notmatch $newEntra) { throw "Unexpected overview: $($manual -join ' | ')" }

    Step 'Rights of the app pool'
    $acl = (icacls $upd) + (icacls "$upd\update.ps1") + (icacls "$upd\config.json") + (icacls 'C:\inetpub\VmPortal')
    if ($acl | Select-String 'IIS AppPool\\VmPortal:.*\((F|M|W|WD)\)') { throw "App pool has too many rights: $acl" }
    if (Test-Path "$upd\work") { throw 'Work folder was left behind.' }
    Write-Host "`nAll Windows tests passed." -ForegroundColor Green
    Write-Host '::notice title=Windows Server test::Install, sign-in, rights, console, update, rollback and checksum refusal all passed.'
} catch {
    $lines = @("Step: $step", "$_", "$($_.ScriptStackTrace)")
    $lines += Get-WinEvent -FilterHashtable @{ LogName = 'Application'; Level = 1, 2, 3; StartTime = (Get-Date).AddMinutes(-20) } -ErrorAction SilentlyContinue | Where-Object ProviderName -match 'IIS|\.NET|VmPortal|WAS|W3SVC' | Select-Object -First 5 | ForEach-Object { "[$($_.ProviderName)] " + $_.Message.Substring(0, [Math]::Min(900, $_.Message.Length)) }
    $lines += & "$env:SystemRoot\System32\inetsrv\appcmd.exe" list sites; $lines += & "$env:SystemRoot\System32\inetsrv\appcmd.exe" list apppools; $lines += netsh http show sslcert | Select-Object -First 14
    if (Test-Path "$upd\status.json") { $lines += Get-Content "$upd\status.json" -Raw }
    if (Test-Path "$tmp/mock.log") { $lines += Get-Content "$tmp/mock.log" -Tail 15 }
    $lines | Write-Host
    Write-Host ('::error title=Windows Server test::' + (($lines -join "`n").Replace('%', '%25').Replace("`r", '').Replace("`n", '%0A')))
    exit 1
} finally { if ($mock) { Stop-Process $mock.Id -Force -ErrorAction SilentlyContinue } }
