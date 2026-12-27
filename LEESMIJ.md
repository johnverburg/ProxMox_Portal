# VM portal

Portal voor Proxmox VE 9.3 met Entra ID-login. Gebruikers zien en beheren alleen de VM's die een beheerder voor hen heeft aangevinkt. Proxmox-hosts zijn voor niemand zichtbaar.

| | Gebruiker | Beheerder |
|---|---|---|
| Welke VM's | alleen aangevinkte | alle |
| Starten, stoppen, herstarten, pauzeren | ja | ja |
| Snapshots maken, bewerken, terugzetten, verwijderen | ja | ja |
| Hardware toevoegen, wijzigen, verwijderen | ja | ja |
| Console | ja | ja |
| VM aanmaken, klonen, verwijderen | nee | ja |
| Rechten, limieten, logboek | nee | ja |

## Installeren

Test eerst met één VM die stuk mag.

### 1. Proxmox

Voer op één host als root uit, met de namen van jullie opslag:

    bash 1-proxmox-inrichten.sh "ceph-vm cephfs"

Neem de opslag voor VM-schijven en die voor ISO-bestanden op. Laat back-upopslag weg. Bewaar het getoonde certificaat als `C:\ProgramData\VmPortal\pve-root-ca.pem` op de portalserver.

Zet geen 2FA op `svc-portal@pve`; de portal kan dan niet inloggen.

### 2. Entra ID

1. **App registrations > New registration**, single tenant. Redirect-URI (type Web): `https://<portaladres>/signin-oidc`
2. **Authentication**: voeg `https://<portaladres>/signout-callback-oidc` toe als tweede redirect-URI. Laat "Access tokens" en "ID tokens" uit.
3. **App roles**: maak twee rollen voor Users/Groups. De waarde moet exact kloppen: `Portal.User` en `Portal.Admin`.
4. **Enterprise applications > de app > Properties**: zet "Assignment required" op Yes.
5. **Users and groups**: koppel de gebruikersgroep aan `Portal.User` en de beheerdersgroep aan `Portal.Admin`. Leden van geneste groepen tellen niet mee.
6. **Certificates & secrets**: upload het publieke deel van een certificaat (aanbevolen), of maak een client secret.
7. **API permissions** (aanbevolen): Microsoft Graph, type Application, `GroupMember.Read.All` en `User.ReadBasic.All`, met admin consent. Hiermee zie je groepsleden al voordat ze voor het eerst inloggen. Zonder deze rechten: laat `UserGroupId` en `AdminGroupId` leeg.
8. Maak een Conditional Access-policy met MFA voor deze app.

Bij een certificaat: zet het met private key in `LocalMachine\My` op de server en geef `IIS AppPool\VmPortal` leesrecht op de private key (certlm.msc > All Tasks > Manage Private Keys).

### 3. Bouwen

Op een werkplek of op de server, met de .NET 10 SDK. Op Windows eerst het blok op gedownloade scripts opheffen:

    Get-ChildItem -Recurse | Unblock-File

    .\scripts\2-bouwen.ps1

### 4. Server

Vooraf nodig:

- een DNS-naam voor de portal en een TLS-certificaat in `LocalMachine\My`
- de ASP.NET Core 10 Hosting Bundle. Installeer eerst IIS, daarna de bundle.
- `pve-root-ca.pem` uit stap 1

Daarna, als administrator in Windows PowerShell 5.1:

    .\scripts\3-installeren.ps1 -HostName vmportal.example.com -TlsThumbprint <thumbprint>

Het script opent `portal.json` om in te vullen en vraagt daarna om het Proxmox-wachtwoord. Geheimen worden versleuteld opgeslagen en staan niet in `portal.json`.

### 5. Firewall

| Van | Naar | Poort |
|---|---|---|
| Gebruikers | Portal | 443 |
| Portal | Alle Proxmox-hosts | 8006 |
| Portal | login.microsoftonline.com, graph.microsoft.com | 443 |
| Gebruikers | Proxmox-hosts | dicht |

### 6. Controleren

1. Log in als beheerder. Je ziet alle VM's.
2. Vink bij **Gebruikers** de test-VM aan voor een testgebruiker.
3. Log in als die gebruiker. Je ziet alleen de test-VM.
4. Doorloop start, stop, snapshot, terugzetten, schijf toevoegen en console.
5. Trek het recht in terwijl de console openstaat. Die sluit binnen ongeveer tien seconden.

## Goed om te weten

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

Bijwerken: bouwen en stap 4 opnieuw uitvoeren. Instellingen en rechten blijven staan. Doe dit ook na de maandelijkse .NET-updates, zodat de inlogbibliotheek meegaat.

Behandel de server als beheersysteem: wie hem overneemt, kan bij alle VM's.

## Onderdelen van anderen

- noVNC 1.7.0 (MPL-2.0), in `src/VmPortal/wwwroot/novnc`, ongewijzigd
- Microsoft.AspNetCore.Authentication.OpenIdConnect (MIT), via NuGet
