# VM portal

Portal voor Proxmox VE 9.3 met Entra ID-login. Gebruikers zien en beheren alleen de VM's die een beheerder voor hen heeft aangevinkt. Proxmox-hosts zijn voor niemand zichtbaar.

| | Gebruiker | Beheerder |
|---|---|---|
| Welke VM's | alleen aangevinkte | alle |
| Starten, stoppen, herstarten, pauzeren | ja | ja |
| Snapshots maken, bewerken, terugzetten, verwijderen | ja | ja |
| Hardware toevoegen, wijzigen, verwijderen | ja | ja |
| Bestaande tags toevoegen en weghalen | ja | ja |
| Console | ja | ja |
| VM aanmaken met een wizard | als een beheerder dat toestaat | ja |
| VM klonen, verwijderen | nee | ja |
| Rechten, limieten, logboek, portal bijwerken | nee | ja |

## Installeren

Test eerst met één VM die stuk mag.

### Welk certificaat gebruik je waar?

Er zijn drie verschillende certificaten. Ze verwisselen is de meest gemaakte fout.

| | 1. Website (TLS) | 2. Entra | 3. Proxmox-CA |
|---|---|---|---|
| **Waarvoor** | https voor de bezoekers van de portal | de portal bewijst zijn identiteit aan Entra ID | de portal controleert of hij met de echte Proxmox-hosts praat |
| **Welk** | jullie certificaat voor het portaladres, of een wildcard | een apart, zelfondertekend certificaat uit stap 2 | het CA-certificaat dat stap 1 toont |
| **Op de portalserver** | `LocalMachine\My`, met private key | `LocalMachine\My`, met private key | bestand `C:\ProgramData\VmPortal\pve-root-ca.pem` |
| **Waar vul je het in** | `3-install.ps1 -TlsThumbprint` | `portal.json`, `Entra.CertificateThumbprint` | `portal.json`, `Proxmox.CaCertificatePath` |
| **Uploaden in Entra** | nee | ja, alleen de `.cer` | nee |
| **Niet nodig als** | altijd nodig | je een client secret gebruikt | de hosts een publiek vertrouwd certificaat hebben: vul dan `""` in |

Gebruik het wildcardcertificaat niet voor Entra. De private key staat vaak op meer servers, en elk daarvan zou zich dan als de portal kunnen voordoen.

### 1. Proxmox

Download `VmPortal-<versie>.zip` van de [nieuwste release](https://github.com/johnverburg/ProxMox_Portal/releases/latest) en pak hem uit. Voer `scripts/1-setup-proxmox.sh` op één host als root uit, met de namen van jullie opslag:

    bash 1-setup-proxmox.sh "ceph-vm cephfs"

Geef alleen namen van opslag op, precies zoals in **Datacenter > Storage** (let op hoofdletters), en geen hostnamen. Eén keer uitvoeren op een willekeurige host is genoeg; de rechten gelden voor het hele cluster. Neem de opslag voor VM-schijven en die voor ISO-bestanden op. Laat back-upopslag weg. Bewaar het getoonde certificaat als `C:\ProgramData\VmPortal\pve-root-ca.pem` op de portalserver.

Het script laat je een wachtwoord kiezen voor `svc-portal@pve`. Bewaar het; stap 3 vraagt erom. Zet geen 2FA op `svc-portal@pve`; de portal kan dan niet inloggen.

### 2. Entra ID

1. **App registrations > New registration**, single tenant. Redirect-URI (type Web): `https://<portaladres>/signin-oidc`
2. **Authentication**: voeg `https://<portaladres>/signout-callback-oidc` toe als tweede redirect-URI. Laat "Access tokens" en "ID tokens" uit.
3. **App roles**: maak twee rollen voor Users/Groups. De waarde moet exact kloppen: `Portal.User` en `Portal.Admin`.
4. **Enterprise applications > de app > Properties**: zet "Assignment required" op Yes.
5. **Groups > New group**: maak twee groepen van het type Security met membership type Assigned, bijvoorbeeld `VM-Portal-Users` en `VM-Portal-Admins`, en voeg de personen rechtstreeks toe. Een groep is iets anders dan een app-rol: de groep zegt *wie*, de rol *wat ze mogen*.
6. **Enterprise applications > de app > Users and groups**: koppel de gebruikersgroep aan `Portal.User` en de beheerdersgroep aan `Portal.Admin`. Leden van geneste groepen tellen niet mee.
7. Maak het **Entra-certificaat** (2) op de portalserver, zie hieronder, of maak een client secret.
8. **API permissions** (aanbevolen): Microsoft Graph, type Application, `GroupMember.Read.All` en `User.ReadBasic.All`, met admin consent. Hiermee zie je groepsleden al voordat ze voor het eerst inloggen. Zonder deze rechten: laat `UserGroupId` en `AdminGroupId` leeg.
9. Maak een Conditional Access-policy met MFA voor deze app.

#### Het Entra-certificaat

Voer dit uit op de portalserver zelf, want de private key kan de machine niet verlaten. Windows PowerShell 5.1, als administrator:

```powershell
$entra = New-SelfSignedCertificate -Subject "CN=VM portal Entra" -CertStoreLocation Cert:\LocalMachine\My -Provider "Microsoft Software Key Storage Provider" -KeyAlgorithm RSA -KeyLength 2048 -HashAlgorithm SHA256 -KeyExportPolicy NonExportable -NotAfter (Get-Date).AddYears(2)
Export-Certificate -Cert $entra -FilePath "$env:USERPROFILE\Desktop\vmportal-entra.cer"
$entra.Thumbprint
```

- Upload `vmportal-entra.cer` bij **App registrations > de app > Certificates & secrets > Certificates** (dus niet bij Enterprise applications).
- Zet de thumbprint in `portal.json` bij `Entra.CertificateThumbprint`.
- Na de vervaldatum kan niemand meer inloggen. Zet die datum in je agenda en zie [Certificaten vernieuwen](#certificaten-vernieuwen).

### 3. Server

Vooraf nodig:

- een DNS-naam voor de portal
- het websitecertificaat (1) in `LocalMachine\My`, zie hieronder
- de ASP.NET Core 10 Hosting Bundle. Installeer eerst IIS, daarna de bundle.
- `pve-root-ca.pem` uit stap 1
- de gedownloade zip, gedeblokkeerd vóór het uitpakken: `Unblock-File .\VmPortal-<versie>.zip`

Websitecertificaat importeren. Je ziet meteen de thumbprint; verwijder het `.pfx`-bestand daarna. De binding in IIS maakt het installatiescript zelf.

```powershell
Import-PfxCertificate -FilePath C:\Temp\website.pfx -CertStoreLocation Cert:\LocalMachine\My -Password (Read-Host "Password" -AsSecureString)
```

Alle certificaten met hun thumbprint bekijken:

```powershell
Get-ChildItem Cert:\LocalMachine\My | Format-List Subject, DnsNameList, NotAfter, HasPrivateKey, Thumbprint
```

Installeren, als administrator in Windows PowerShell 5.1. Gebruik hier de thumbprint van het **websitecertificaat**, niet die van het Entra-certificaat:

```powershell
$tls = '<thumbprint van het websitecertificaat>'
.\scripts\3-install.ps1 -HostName vmportal.example.com -TlsThumbprint $tls
```

Het script opent `portal.json` om in te vullen. Je mag het bestand ook zelf vooraf maken als `C:\ProgramData\VmPortal\portal.json`.

| Instelling | Waarde |
|---|---|
| `Portal.PublicUrl` | het exacte adres, met `https://` en zonder pad |
| `Entra.TenantId`, `Entra.ClientId` | **App registrations > de app > Overview**: Directory (tenant) ID en Application (client) ID, niet de Object ID |
| `Entra.CertificateThumbprint` | thumbprint van het **Entra-certificaat** (2); leeg bij een client secret |
| `Entra.UserGroupId`, `Entra.AdminGroupId` | **Groups > de groep > Overview**: Object ID. Allebei invullen of allebei leeg laten |
| `Proxmox.Hosts` | alle hosts, met een naam die in hun certificaat staat |
| `Proxmox.CaCertificatePath` | pad van `pve-root-ca.pem` (3), of `""` als de hosts een publiek vertrouwd certificaat hebben |

Daarna vraagt het script om `Proxmox:Password`. Dat is het wachtwoord van `svc-portal@pve` uit stap 1, nooit het root-wachtwoord. Je ziet niets tijdens het typen of plakken. Geheimen worden versleuteld opgeslagen en staan niet in `portal.json`.

Het script geeft de app pool ook leesrecht op de private key van het Entra-certificaat.

### 4. Firewall

| Van | Naar | Poort |
|---|---|---|
| Gebruikers | Portal | 443 |
| Portal | Alle Proxmox-hosts | 8006 |
| Portal | login.microsoftonline.com, graph.microsoft.com | 443 |
| Portal | api.github.com, github.com, release-assets.githubusercontent.com (updates) | 443 |
| Gebruikers | Proxmox-hosts | dicht |

### 5. Controleren

1. Log in als beheerder. Je ziet alle VM's.
2. Vink bij **Gebruikers** de test-VM aan voor een testgebruiker.
3. Log in als die gebruiker. Je ziet alleen de test-VM.
4. Doorloop start, stop, snapshot, terugzetten, schijf toevoegen en console.
5. Trek het recht in terwijl de console openstaat. Die sluit binnen ongeveer tien seconden.

## VM's aanmaken

Gebruikers kunnen zelf VM's aanmaken met een wizard van acht stappen, als een beheerder dat toestaat. De maker krijgt het vinkje voor zijn VM meteen. Eenmalig instellen:

1. **Rechten in Proxmox.** Voer `1-setup-proxmox.sh` van deze versie opnieuw uit op één host (het wachtwoord blijft hetzelfde), of alleen deze opdrachten als root. Op de pagina **Limieten** zie je of beide rechten er zijn.

   ```bash
   pveum role add VmPortalHA --privs "Sys.Console"
   pveum acl modify / --users svc-portal@pve --roles VmPortalHA --propagate 0
   pveum role add VmPortalNodes --privs "Sys.Audit"
   pveum acl modify /nodes --users svc-portal@pve --roles VmPortalNodes
   ```

   Het eerste recht is nodig om VM's aan High Availability toe te voegen. **Laat `--propagate 0` staan:** anders krijgt het account ook toegang tot de shell van de hosts. Het account kan de HA-instellingen van alle VM's wijzigen. Het tweede recht is alleen lezen en toont de belasting van de hosts.
2. **Limieten > Vaste waarden voor nieuwe VM's.** Kies de ISO-opslag, de schijfopslag en het netwerk, en vul de toegestane VLAN's in, elk met een naam die gebruikers achter het nummer zien. Daarna gelden ze voor gebruikers ook op het tabblad Hardware. Wat een VM al heeft, mag blijven. Beheerders blijven daar vrij.
3. **Limieten > Limieten voor gebruikers.** Standaard mag een gebruiker 3 VM's per kalendermaand aanmaken.
4. **Gebruikers > de persoon > Mag VM's aanmaken.** Met *Teller resetten* begint de maand voor die persoon opnieuw.

Goed om te weten:

- Elke nieuwe VM en kloon wordt aan High Availability toegevoegd. Zet zo'n VM uit met **Afsluiten** in de portal: sluit je hem in de VM zelf af, dan start HA hem weer op.
- De host wordt één keer gekozen, bij het aanmaken: die waarvan het drukste onderdeel (processor of geheugen) het minst belast is en die genoeg vrij geheugen heeft. HA kan de VM later verplaatsen.
- Bij Windows is een tweede cd-station met de VirtIO-drivers verplicht. De installatie van Windows toont de schijf nadat je daarvan de driver `vioscsi` hebt geladen.
- Verwijderde VM's tellen mee voor de maand. Mislukte pogingen niet.

## Bijwerken

Beheerders hebben bovenin een knop **Updates**. Die wordt geel als er een nieuwe release is. Met **Nu bijwerken** is de portal ongeveer een minuut weg en vernieuwt de pagina zich daarna zelf. Instellingen, rechten en logboek blijven staan en je blijft ingelogd. VM's blijven aan; open consoles worden gesloten. Er wordt nooit iets geïnstalleerd zonder klik.

- De portal zet alleen een verzoek klaar en kan zijn eigen programmabestanden niet wijzigen. De geplande taak "VM portal update" haalt de release op, vergelijkt hem met het SHA-256-controlegetal van GitHub, maakt een back-up en vervangt de bestanden. Start de nieuwe versie niet, dan komt de vorige terug.
- **Wie in deze repository een release kan publiceren, kan na een klik van een beheerder code op de portalserver uitvoeren.** Beveilig het GitHub-account met MFA. Het controlegetal ontdekt een beschadigde download, geen gekaapt GitHub-account.
- De knop werkt alleen zolang de repository openbaar is. Wil je hem niet, installeer dan met `-NoUpdater`.
- Handmatig: download de nieuwe release en voer stap 3 opnieuw uit. Gebruik nooit het installatiescript uit een oudere map, want dat zet de oude versie terug. Dat is ook één keer nodig vanaf versie 1.2.0 of ouder.
- De maandelijkse .NET-updates (Hosting Bundle) installeer je zelf op de server.

## Problemen oplossen

Voer alles uit op de portalserver, in Windows PowerShell 5.1 als administrator. Begin met de laatste meldingen van de portal; daar staat de oorzaak meestal in:

```powershell
Get-WinEvent -FilterHashtable @{LogName='Application'; StartTime=(Get-Date).AddMinutes(-15)} |
  Where-Object ProviderName -match '\.NET|IIS' | Select-Object -First 5 | Format-List TimeCreated, Message
```

Na elke wijziging in `portal.json`: `Restart-WebAppPool VmPortal`

**Het setupscript zegt dat een opslag niet bestaat.** Waarschijnlijk heb je een hostnaam meegegeven of kloppen de hoofdletters niet. Geef alleen namen van opslag op. Er is nog niets gewijzigd.

**Bij het maken van een certificaat vraagt Windows om een smartcard.** Klik op Cancel en voeg `-Provider "Microsoft Software Key Storage Provider"` toe, zoals in stap 2.

**Het installatiescript blijft staan op "1. IIS components".** IIS toevoegen kan enkele minuten duren. Klik in het venster en druk één keer op Enter: door een klik pauzeert de console. Gebeurt er na tien minuten niets, druk dan op Ctrl+C, herstart de server en voer het script opnieuw uit.

**"The ASP.NET Core 10 Hosting Bundle is missing".** De bundle is vóór IIS geïnstalleerd, of alleen de .NET SDK staat erop. Voer de installatie van de Hosting Bundle opnieuw uit (Repair), daarna `iisreset` en het script.

**HTTP-fout 500.19 of 404.15.** Dit zijn fouten in oudere versies (500.19 vóór 1.3.0, 404.15 in 1.3.0). Installeer de nieuwste release. 404.15 los je tijdelijk zo op; open daarna het portaladres opnieuw en vernieuw niet de foutpagina:

```powershell
& "$env:windir\System32\inetsrv\appcmd.exe" set config "VmPortal" /section:requestFiltering /requestLimits.maxQueryString:8192 /commit:apphost
```

**"Geen toegang" en het adres eindigt op `?reason=signin`.** De portal kon het inloggen niet afronden. Kijk in de meldingen hierboven:

- `CryptographicException: The system cannot find the file specified`, `Keyset does not exist` of `Access is denied`: de portal kan de private key van het **Entra-certificaat** niet openen. Dit zoekt uit of de sleutel er is en geeft dan het leesrecht:

```powershell
$thumb = (Get-Content C:\ProgramData\VmPortal\portal.json -Raw | ConvertFrom-Json).Entra.CertificateThumbprint
$cert = Get-Item "Cert:\LocalMachine\My\$thumb"
$file = $null
try {
    $key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
    $file = "$env:ProgramData\Microsoft\Crypto\Keys\$($key.Key.UniqueName)"
} catch { "ERROR: $($_.Exception.Message)" }
if ($file -and (Test-Path $file)) {
    icacls $file /grant "IIS AppPool\VmPortal:(R)"
    Restart-WebAppPool VmPortal
} else { 'The key is not here. Make a new Entra certificate (step 2).' }
```

- `AADSTS700027` of `invalid_client`: de `.cer` van het **Entra-certificaat** is niet geüpload bij de app, of `Entra.CertificateThumbprint` hoort bij een ander certificaat.
- `AADSTS50011`: de redirect-URI in Entra verschilt van `Portal.PublicUrl` + `/signin-oidc`.

**"Geen toegang" zonder `?reason=signin`.** Je bent ingelogd, maar hebt geen rol. Controleer of je groep is gekoppeld bij **Enterprise applications > de app > Users and groups**, of je rechtstreeks lid bent en of de rollen precies `Portal.User` en `Portal.Admin` heten. Log daarna opnieuw in.

**De groepen zijn niet te vinden in Entra.** App-rollen zijn geen groepen. De groepen maak je apart onder **Groups** (stap 2, punt 5). Nieuwe groepen verschijnen soms pas na een paar minuten.

**Het virtualisatieplatform is niet bereikbaar.** De portal bereikt geen enkele host, of vertrouwt het certificaat niet. Dit toont per host welk certificaat hij gebruikt en of Windows het vertrouwt:

```powershell
foreach ($h in (Get-Content C:\ProgramData\VmPortal\portal.json -Raw | ConvertFrom-Json).Proxmox.Hosts) {
    try {
        $t = New-Object Net.Sockets.TcpClient
        if (-not $t.ConnectAsync($h, 8006).Wait(4000)) { throw 'port 8006 cannot be reached' }
        $script:e = ''
        $s = New-Object Net.Security.SslStream($t.GetStream(), $false, { param($a, $b, $c, $d) $script:e = $d; $true })
        $s.AuthenticateAsClient($h)
        "$h | error: $script:e | $($s.RemoteCertificate.Subject) | issuer: $($s.RemoteCertificate.Issuer)"
    } catch { "$h | FAILED: $($_.Exception.GetBaseException().Message)" } finally { $t.Close() }
}
```

| Uitkomst | Betekenis en oplossing |
|---|---|
| `error: None` | De hosts hebben een certificaat dat Windows vertrouwt, zoals jullie eigen wildcard. De **Proxmox-CA** is dan niet het juiste controlemiddel: zet `CaCertificatePath` op `""`, zie hieronder |
| `RemoteCertificateChainErrors`, uitgever "Proxmox Virtual Environment" | Het standaardcertificaat van Proxmox. `CaCertificatePath` moet naar `pve-root-ca.pem` van dit cluster wijzen |
| `RemoteCertificateNameMismatch` | De naam in `Proxmox.Hosts` staat niet in het certificaat |
| `FAILED` | DNS of firewall: de portalserver moet poort 8006 op alle hosts bereiken |

De certificaten door Windows laten controleren:

```powershell
$f = 'C:\ProgramData\VmPortal\portal.json'
(Get-Content $f -Raw) -replace '("CaCertificatePath"\s*:\s*)"[^"]*"', '$1""' | Set-Content $f -Encoding utf8
Restart-WebAppPool VmPortal
```

De controle blijft gewoon aan. Vernieuw het certificaat op de hosts op tijd; na de vervaldatum valt de verbinding weg.

**De portal kan niet inloggen op het virtualisatieplatform.** Het wachtwoord van `svc-portal@pve` klopt niet, of er staat 2FA op. Opnieuw instellen:

```powershell
dotnet C:\inetpub\VmPortal\VmPortal.dll set-secret Proxmox:Password
Restart-WebAppPool VmPortal
```

**De knop Updates vindt niets.** Kies **Updates > Opnieuw controleren**. Is GitHub niet bereikbaar, dan blokkeert de firewall de adressen uit stap 4. Blijft de update zelf wachten, kijk dan in Taakplanner naar "VM portal update" of voer `3-install.ps1` uit de nieuwste release opnieuw uit.

## Certificaten vernieuwen

Vernieuwen gaat vóór en na de vervaldatum op dezelfde manier. Doe het een paar weken eerder, dan merkt niemand er iets van. De nummers verwijzen naar de tabel "Welk certificaat gebruik je waar?".

| Verlopen | Wat je merkt | Oplossing |
|---|---|---|
| 1. Website | De browser waarschuwt dat de verbinding niet privé is en gaat niet verder | A |
| 2. Entra | Niemand kan inloggen: "Geen toegang" met `?reason=signin`. Wie al is ingelogd, kan door tot het einde van de sessie | B |
| Entra client secret, als je dat gebruikt | Hetzelfde als bij 2, met `AADSTS7000222` in de meldingen | C |
| Certificaat op de Proxmox-hosts | "Het virtualisatieplatform is nu niet bereikbaar" | D |

VM's blijven in alle gevallen gewoon aan. Beheerders kunnen altijd in Proxmox zelf terecht.

**De portal waarschuwt zelf.** Beheerders zien rechtsboven een blokje per certificaat: groen zolang het geldig is, rood vanaf twee weken voor de vervaldatum. Klik op een blokje voor de details. De portal kijkt naar de certificaten die echt in gebruik zijn, dus een vernieuwd certificaat verschijnt vanzelf binnen vijf minuten. De hosts zijn genummerd in de volgorde van `portal.json`. Alleen een client secret kan de portal niet tonen.

**Alle vervaldatums bekijken in PowerShell** (portalserver, Windows PowerShell 5.1 als administrator):

```powershell
Import-Module WebAdministration
$settings = Get-Content C:\ProgramData\VmPortal\portal.json -Raw | ConvertFrom-Json
$used = [ordered]@{
    'Website (TLS)' = (Get-WebBinding -Name VmPortal -Protocol https).certificateHash
    'Entra'         = $settings.Entra.CertificateThumbprint
}
foreach ($name in $used.Keys) {
    $c = Get-Item "Cert:\LocalMachine\My\$($used[$name])" -ErrorAction SilentlyContinue
    if ($c) { '{0,-28} {1:yyyy-MM-dd}  {2}' -f $name, $c.NotAfter, $c.Thumbprint } else { '{0,-28} not found' -f $name }
}
foreach ($h in $settings.Proxmox.Hosts) {
    try {
        $t = New-Object Net.Sockets.TcpClient
        if (-not $t.ConnectAsync($h, 8006).Wait(4000)) { throw 'port 8006 cannot be reached' }
        $s = New-Object Net.Security.SslStream($t.GetStream(), $false, { $true })
        $s.AuthenticateAsClient($h)
        $c = New-Object Security.Cryptography.X509Certificates.X509Certificate2 $s.RemoteCertificate
        '{0,-28} {1:yyyy-MM-dd}  {2}' -f $h, $c.NotAfter, $c.Thumbprint
    } catch { "$h FAILED: $($_.Exception.GetBaseException().Message)" } finally { $t.Close() }
}
```

Een wildcardcertificaat wordt vaak voor de website én de Proxmox-hosts gebruikt. Doe dan A **en** D.

### A. Websitecertificaat (1)

Op de portalserver, als administrator. Zet de nieuwe `.pfx` eerst in `C:\Temp`:

```powershell
$new = Import-PfxCertificate -FilePath C:\Temp\website-new.pfx -CertStoreLocation Cert:\LocalMachine\My -Password (Read-Host "Wachtwoord" -AsSecureString)
Import-Module WebAdministration
(Get-WebBinding -Name VmPortal -Protocol https).AddSslCertificate($new.Thumbprint, 'My')
Remove-Item C:\Temp\website-new.pfx
```

Dit werkt direct, zonder herstart. In Entra ID en `portal.json` verandert niets.

### B. Entra-certificaat (2)

**1. Maak een nieuw certificaat**, op de portalserver als administrator:

```powershell
$new = New-SelfSignedCertificate -Subject "CN=VM portal Entra $(Get-Date -Format yyyy)" -CertStoreLocation Cert:\LocalMachine\My -Provider "Microsoft Software Key Storage Provider" -KeyAlgorithm RSA -KeyLength 2048 -HashAlgorithm SHA256 -KeyExportPolicy NonExportable -NotAfter (Get-Date).AddYears(2)
Export-Certificate -Cert $new -FilePath "$env:USERPROFILE\Desktop\vmportal-entra-new.cer"
$new.Thumbprint
```

**2. Upload** `vmportal-entra-new.cer` in Entra: **App registrations > de app > Certificates & secrets > Certificates > Upload certificate**. Laat het oude nog even staan; ze werken naast elkaar.

**3. Schakel over**, met de thumbprint uit punt 1. Dit geeft de app pool leesrecht op de nieuwe sleutel, past `portal.json` aan en herstart de portal:

```powershell
$thumb = '<thumbprint van het nieuwe Entra-certificaat>'
$cert = Get-Item "Cert:\LocalMachine\My\$thumb" -ErrorAction Stop
$key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
icacls "$env:ProgramData\Microsoft\Crypto\Keys\$($key.Key.UniqueName)" /grant "IIS AppPool\VmPortal:(R)"
$f = 'C:\ProgramData\VmPortal\portal.json'
(Get-Content $f -Raw) -replace '("CertificateThumbprint"\s*:\s*)"[^"]*"', ('$1"' + $thumb + '"') | Set-Content $f -Encoding utf8
Restart-WebAppPool VmPortal
```

**4. Test en ruim op.** Meld je af en log opnieuw in. Lukt dat, verwijder dan het oude certificaat in Entra en op de server:

```powershell
Remove-Item 'Cert:\LocalMachine\My\<thumbprint van het oude Entra-certificaat>' -DeleteKey
```

Zet de nieuwe vervaldatum in je agenda.

### C. Entra client secret

Maak een nieuw secret bij **Certificates & secrets > Client secrets** en kopieer de **Value**, niet de Secret ID. Daarna op de portalserver, als administrator:

```powershell
dotnet C:\inetpub\VmPortal\VmPortal.dll set-secret Entra:ClientSecret
Restart-WebAppPool VmPortal
```

### D. Certificaat op de Proxmox-hosts

**Een eigen certificaat, zoals een wildcard** (`CaCertificatePath` is `""`). Vervang het op elke host. In de Proxmox-interface: **host > System > Certificates > Upload Custom Certificate**, met de private key en het certificaat inclusief de tussencertificaten.

Of in de shell van elke host, als root. Maak eerst van de `.pfx` de bestanden die Proxmox nodig heeft; elk commando vraagt om het wachtwoord van de `.pfx`:

```bash
umask 077
openssl pkcs12 -in website-new.pfx -clcerts -nokeys | openssl x509 > fullchain.pem
openssl pkcs12 -in website-new.pfx -cacerts -nokeys | sed -n '/BEGIN CERT/,/END CERT/p' >> fullchain.pem
openssl pkcs12 -in website-new.pfx -nocerts -nodes | openssl pkey > key.pem
```

Installeer ze daarna en verwijder de bestanden, want `key.pem` is niet beveiligd:

```bash
pvenode cert set fullchain.pem key.pem --force 1 --restart 1
pvenode cert info
rm website-new.pfx fullchain.pem key.pem
```

`pvenode` herstart alleen de webinterface van die host; VM's blijven aan. Op de portalserver verandert niets, zolang Windows de uitgever van het nieuwe certificaat vertrouwt.

**Het standaardcertificaat van Proxmox** (`CaCertificatePath` wijst naar `pve-root-ca.pem`). Proxmox vernieuwt dat zelf tijdens de dagelijkse updatetaak, vanaf twee weken voor de vervaldatum. Is ook de CA van het cluster veranderd, vervang dan het bestand (3) op de portalserver. Toon het nieuwe op een host:

```bash
cat /etc/pve/pve-root-ca.pem
```

Sla het op als `C:\ProgramData\VmPortal\pve-root-ca.pem` en voer `Restart-WebAppPool VmPortal` uit.

## Goed om te weten

- **Tags:** de portal toont de tags die in Proxmox bestaan en maakt nooit nieuwe. Een tag bestaat zolang minstens één VM hem heeft. Wil je een tag altijd kunnen kiezen? Zet hem in Proxmox bij **Datacenter > Options > User Tag Access** in de lijst met vaste tags. Tags bij **Registered Tags** zijn in de portal niet te wijzigen, want daarvoor is `Sys.Modify` op `/` nodig; een VM die er een heeft, houdt hem.
- **Thema**: rechtsboven kies je het standaardthema of het donkere thema. De keuze wordt per browser onthouden en geldt ook voor de console. Zonder keuze volgt de portal de instelling van je computer.
- **Rechten** gelden direct. Zijn beide groep-ID's ingevuld, dan stopt ook een lopende sessie binnen ongeveer tien minuten nadat iemand uit de groep is gehaald. Zonder groep-ID's loopt die sessie door tot maximaal `SessionHours` uur; haal bij spoed dan ook de vinkjes weg. Iedereen direct uitloggen kan door de map `keys` en `secrets.json` te verwijderen en het installatiescript opnieuw uit te voeren.
- **Koppel mensen via de groepen** aan de app-rollen, niet los. Wie los is gekoppeld, wordt bij ingevulde groep-ID's na tien minuten uitgelogd.
- **Hergebruikte VM-nummers**: een recht hoort bij de unieke identiteit van een VM. Een nieuwe VM met een oud nummer erft geen rechten. Zet je een VM terug uit een back-up, controleer dan of de vinkjes er nog staan.
- **PCI en USB** werken alleen via Resource Mappings in Proxmox. Een apparaat rechtstreeks doorgeven kan volgens Proxmox alleen als root.
- **Niet in de portal**: migreren (daarvoor moet je hosts kiezen) en back-up en restore. Een beheerder doet dat in Proxmox of Veeam.
- **Console**: `Tekst typen` gebruikt de Amerikaanse toetsenbordindeling. Controleer een wachtwoord met leestekens eerst in een zichtbaar veld.
- **Proxmox-log**: daar staat altijd `svc-portal@pve`. Wie het echt deed, staat in het logboek van de portal.

## Taal

Rechtsboven kies je Nederlands of English. De keuze wordt per browser onthouden. Zonder keuze volgt de portal de browsertaal: Nederlands bij een Nederlandse browser, anders Engels.

- Foutmeldingen van Proxmox zelf zijn altijd Engels.
- Het logboek wordt in het Nederlands opgeslagen en bij het tonen vertaald. Zoeken op een actie werkt in beide talen.
- Een tekst aanpassen of toevoegen: `src/VmPortal/wwwroot/js/en.js`. Links staat het Nederlands (de sleutel), rechts het Engels.

## Beheer

Alles staat in `C:\ProgramData\VmPortal`. Neem die map mee in de back-up.

| Bestand | Inhoud |
|---|---|
| `portal.json` | instellingen |
| `permissions.json` | rechten en limieten (`.bak` = vorige versie) |
| `secrets.json`, `keys` | versleutelde geheimen; alleen te lezen op deze server |
| `audit` | logboek, één bestand per maand |

Na een herstel op een andere server: verwijder `keys` en `secrets.json` en voer het installatiescript opnieuw uit.

Geheim wijzigen: `dotnet C:\inetpub\VmPortal\VmPortal.dll set-secret Proxmox:Password` als administrator, daarna de app pool herstarten. Wijzig je `portal.json`, herstart dan ook de app pool.

Behandel de server als beheersysteem: wie hem overneemt, kan bij alle VM's.

## Onderdelen van anderen

- noVNC 1.7.0 (MPL-2.0), in `src/VmPortal/wwwroot/novnc`, ongewijzigd
- Microsoft.AspNetCore.Authentication.OpenIdConnect (MIT), via NuGet
