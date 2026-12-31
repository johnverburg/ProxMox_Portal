# VM portal

A self-service web portal for **Proxmox VE 9.3** virtual machines, hosted in **IIS** on Windows
Server 2025, with sign-in through **Microsoft Entra ID**. Users see and manage only the VMs an
administrator has ticked for them. Proxmox hosts are never shown to anyone, not even in error
messages.

Same look and controls as the Johnny Bravo apps. Interface in Dutch and English, with a default and
a dark theme. Dutch manual: [README.nl.md](README.nl.md).

![All VMs](docs/screenshot-vms.png)

| Hardware | Dark mode |
|---|---|
| ![Hardware](docs/screenshot-hardware.png) | ![Dark mode](docs/screenshot-dark.png) |

> **Status:** every change is installed and tested automatically on Windows Server 2025 with IIS,
> against simulated Proxmox, Entra ID and Microsoft Graph servers. It has not been used on a
> production cluster yet, so start with one VM that is allowed to break.

## What it does

| | User | Administrator |
|---|---|---|
| Visible VMs | only the ticked ones | all |
| Start, stop, restart, pause | yes | yes |
| Create, edit, roll back and delete snapshots | yes | yes |
| Add, change and remove hardware | yes | yes |
| Add and remove existing tags | yes | yes |
| Full console in the browser | yes | yes |
| Create VMs with a wizard | when an administrator allows it | yes |
| Clone and delete VMs | no | yes |
| Rights, limits and activity log | no | yes |
| Update the portal with one button | no | yes |
| See the certificates and their expiry dates | no | yes |

- An Entra group decides who can sign in, and who is a user or an administrator.
- Administrators tick the VMs per user. Withdrawing a right also closes an open console.
- CPU, memory and disk limits per VM are unlimited by default and can be set in the portal.
- New VMs get fixed storage and network, a VLAN from your list and High Availability, and start on the
  least loaded host. See [Creating VMs](#creating-vms).
- Virtual machines only; LXC containers are not shown.

## How it works

```
Browser ──443──> IIS / VM portal ──8006──> Proxmox hosts
                       └────────443──────> Entra ID, Microsoft Graph
```

The browser never talks to Proxmox. The portal uses one service account, checks the rights on
every request and relays the console itself. It needs no database: settings, rights and the log are
files in `C:\ProgramData\VmPortal`.

## Installation

### What you need

- A Proxmox VE 9.3 cluster and root access to one host
- Windows Server 2025 with a DNS name for the portal, such as `vmportal.example.com`
- A TLS certificate for that name, with private key (a wildcard such as `*.example.com` is fine)
- Rights in Entra ID to register an app and grant admin consent

### Which certificate goes where

Three different certificates play a part. Mixing them up is the most common mistake.

| | 1. Website (TLS) | 2. Entra | 3. Proxmox CA |
|---|---|---|---|
| **What for** | https for the visitors of the portal | the portal proves its own identity to Entra ID | the portal checks that it talks to the real Proxmox hosts |
| **Which one** | your certificate for the portal address, or a wildcard | a separate, self-signed one, made in step 2 | the CA certificate printed in step 1 |
| **On the portal server** | `LocalMachine\My`, with private key | `LocalMachine\My`, with private key | file `C:\ProgramData\VmPortal\pve-root-ca.pem` |
| **Where you use it** | `3-install.ps1 -TlsThumbprint` | `portal.json`, `Entra.CertificateThumbprint` | `portal.json`, `Proxmox.CaCertificatePath` |
| **Upload to Entra** | no | yes, only the `.cer` | no |
| **Not needed when** | never | you use a client secret | your hosts have a publicly trusted certificate: then use `""` |

Do not use the wildcard certificate for Entra. Its private key is often on more servers, and each of
them could then pose as the portal.

### Step 1: Proxmox

Download `VmPortal-<version>.zip` from the
[latest release](https://github.com/johnverburg/ProxMox_Portal/releases/latest) and unpack it. Copy
`scripts/1-setup-proxmox.sh` to one host and run it as root, with the names of the storage the
portal may use:

```bash
bash 1-setup-proxmox.sh "ceph-vm cephfs"
```

Give only storage names, exactly as in **Datacenter > Storage** (upper and lower case matter), and no
host names. Include the storage for VM disks and the one for ISO files. Leave out backup storage. Run
it once, on any host: the rights apply to the whole cluster. The script
creates the account `svc-portal@pve` and its roles, and asks you to choose a password. Keep it: the
install script asks for it in step 4. Do not enable two-factor authentication on this account, because the portal could then not sign in.

At the end the script prints the cluster's CA certificate. Save it on the portal server as
`C:\ProgramData\VmPortal\pve-root-ca.pem` (create the folder if needed), including the lines
`-----BEGIN CERTIFICATE-----` and `-----END CERTIFICATE-----`.

Do your hosts show a normal padlock in the browser, with a certificate of your own? Then you do not
need this file, see [The virtualization platform cannot be reached](#the-virtualization-platform-cannot-be-reached).

### Step 2: Entra ID

1. **App registrations > New registration**: single tenant, redirect URI of type Web:
   `https://vmportal.example.com/signin-oidc`
2. **Authentication**: add a second redirect URI,
   `https://vmportal.example.com/signout-callback-oidc`. Leave "Access tokens" and "ID tokens" off.
3. **App roles**: create two roles for Users/Groups. The values must be exactly `Portal.User` and
   `Portal.Admin`.
4. **Enterprise applications > your app > Properties**: set "Assignment required" to Yes.
5. **Groups > New group**: create two security groups with membership type Assigned, for example
   `VM-Portal-Users` and `VM-Portal-Admins`, and add the people directly. These groups are something
   else than the app roles: the group says *who*, the role says *what they may do*.
6. **Enterprise applications > your app > Users and groups**: assign the user group to `Portal.User` and the administrator group to
   `Portal.Admin`. Members of nested groups do not count.
7. Make the **Entra certificate** (2) on the portal server, see below, or create a client secret.
8. **API permissions** (recommended): Microsoft Graph, type Application, `GroupMember.Read.All` and
   `User.ReadBasic.All`, with admin consent. Group members are then listed before their first
   sign-in, and a session ends when someone leaves the group. Without these permissions, leave
   `UserGroupId` and `AdminGroupId` empty in step 4.
9. Create a Conditional Access policy that requires MFA for this app.

#### The Entra certificate

Run this on the portal server itself, because the private key cannot leave the machine where you make
it. Use Windows PowerShell 5.1 as administrator:

```powershell
$entra = New-SelfSignedCertificate -Subject "CN=VM portal Entra" -CertStoreLocation Cert:\LocalMachine\My -Provider "Microsoft Software Key Storage Provider" -KeyAlgorithm RSA -KeyLength 2048 -HashAlgorithm SHA256 -KeyExportPolicy NonExportable -NotAfter (Get-Date).AddYears(2)
Export-Certificate -Cert $entra -FilePath "$env:USERPROFILE\Desktop\vmportal-entra.cer"
$entra.Thumbprint
```

- Upload `vmportal-entra.cer` under **App registrations > your app > Certificates & secrets >
  Certificates** (not under Enterprise applications).
- Put the thumbprint in `portal.json` as `Entra.CertificateThumbprint` in step 4.
- Nobody can sign in after it expires. Put the date in your calendar and see
  [Renewing certificates](#renewing-certificates).

### Step 3: Prepare the server

1. Install IIS: `Install-WindowsFeature Web-Server, Web-WebSockets, Web-Mgmt-Console`
2. Then install the **ASP.NET Core 10 Hosting Bundle** from the
   [.NET download page](https://dotnet.microsoft.com/download/dotnet/10.0) and run `iisreset`.
   The order matters.
3. Import the **website certificate** (1), if it is not there yet. This also shows its thumbprint:

   ```powershell
   Import-PfxCertificate -FilePath C:\Temp\website.pfx -CertStoreLocation Cert:\LocalMachine\My -Password (Read-Host "Password" -AsSecureString)
   ```

   Delete the `.pfx` file afterwards. IIS needs no manual binding; the install script makes it. To
   see all certificates and thumbprints:

   ```powershell
   Get-ChildItem Cert:\LocalMachine\My | Format-List Subject, DnsNameList, NotAfter, HasPrivateKey, Thumbprint
   ```
4. Check that `pve-root-ca.pem` from step 1 is in `C:\ProgramData\VmPortal`.
5. Unblock the downloaded zip before unpacking it on the server:
   `Unblock-File .\VmPortal-<version>.zip`

### Step 4: Install

In Windows PowerShell 5.1, as administrator, in the unpacked folder:

```powershell
$tls = '<thumbprint of the website certificate>'
.\scripts\3-install.ps1 -HostName vmportal.example.com -TlsThumbprint $tls
```

Do not use the thumbprint of the Entra certificate here.

The script creates the site, the app pool and the update helper, then opens `portal.json` in Notepad. Fill in:

| Setting | Value |
|---|---|
| `Portal.PublicUrl` | the exact address, `https://` included, without a path |
| `Portal.SessionHours` | how long a sign-in stays valid |
| `Entra.TenantId`, `Entra.ClientId` | **App registrations > your app > Overview**: Directory (tenant) ID and Application (client) ID, not the Object ID |
| `Entra.CertificateThumbprint` | thumbprint of the **Entra certificate** (2); leave empty when using a client secret |
| `Entra.UserGroupId`, `Entra.AdminGroupId` | **Groups > the group > Overview**: Object ID. Fill in both, or neither |
| `Proxmox.Hosts` | all hosts, by a name that is in their certificate; the portal fails over between them |
| `Proxmox.CaCertificatePath` | path of `pve-root-ca.pem` (3), or `""` when your hosts have a publicly trusted certificate |

Save and close Notepad. You can also prepare the file yourself as `C:\ProgramData\VmPortal\portal.json`;
the script then uses it and does not open Notepad.

The script asks for `Proxmox:Password`. That is the password of `svc-portal@pve` from step 1, never
the root password. Nothing is shown while you type or paste. If you use a client secret for Entra,
the script asks for that too. Both are stored encrypted, never in `portal.json`.

The script also gives the app pool read access to the private key of the Entra certificate.

### Step 5: Firewall

| From | To | Port |
|---|---|---|
| Users | Portal | 443 |
| Portal | all Proxmox hosts | 8006 |
| Portal | `login.microsoftonline.com`, `graph.microsoft.com` | 443 |
| Portal | `api.github.com`, `github.com`, `release-assets.githubusercontent.com` (updates) | 443 |
| Users | Proxmox hosts | closed |

### Step 6: Check

1. Sign in as an administrator. You see all VMs.
2. Under **Users**, tick the test VM for a test user.
3. Sign in as that user. Only the test VM is visible.
4. Try start, stop, snapshot, rollback, adding a disk and the console.
5. Withdraw the right while the console is open. It closes within about ten seconds.

Something wrong? See [Troubleshooting](#troubleshooting).

## Creating VMs

Users can create VMs with a wizard of eight steps when an administrator allows it. The VM is ticked for
its maker right away. Set this up once:

1. **Rights in Proxmox.** Run `1-setup-proxmox.sh` of this version again on one host (the password stays
   the same), or only these commands as root. The **Limits** page of the portal shows whether both rights are there.

   ```bash
   pveum role add VmPortalHA --privs "Sys.Console"
   pveum acl modify / --users svc-portal@pve --roles VmPortalHA --propagate 0
   pveum role add VmPortalNodes --privs "Sys.Audit"
   pveum acl modify /nodes --users svc-portal@pve --roles VmPortalNodes
   ```

   The first right is needed to add VMs to High Availability. **Keep `--propagate 0`:** without it the
   account also gets access to the shell of the hosts. The account can change the HA settings of all VMs.
   The second right is read-only and shows the load of the hosts.
2. **Limits > Fixed values for new VMs.** Choose the ISO storage, the disk storage and the network, and
   enter the allowed VLANs, each with a name that users see behind the number. From then on they also apply to users on the Hardware tab. What a VM already
   has may stay. Administrators stay free there.
3. **Limits > Limits for users.** By default a user can create 3 VMs per calendar month.
4. **Users > the person > May create VMs.** *Reset counter* gives the person a fresh month.

Good to know:

- Every new VM and clone is added to High Availability. Turn such a VM off with **Shut down** in the portal: when it is shut down from
  the inside, HA starts it again.
- The host is chosen once, at creation: the one whose busiest part (processor or memory) is least loaded and that
  has enough free memory. HA may move the VM later.
- For Windows a second CD drive with the VirtIO drivers is required. Windows Setup shows the disk after
  you load the `vioscsi` driver from it.
- Deleted VMs still count for the month. A creation that fails does not.

## Updating

Administrators have an **Updates** button at the top. It turns yellow when a new release is
available. Choose **Update now**: the portal is away for about a minute and the page then reloads by
itself. Settings, rights and the log are kept, and you stay signed in. VMs keep running; open
consoles are closed. Updates are never installed without a click.

What happens on the server:

1. The portal only leaves a request with the version number. It has no write access to its own
   program files.
2. A helper (the scheduled task "VM portal update", which looks once a minute) downloads that release
   from this repository and compares it with the SHA-256 checksum GitHub publishes.
3. It backs up the current version, replaces the files and checks that the portal starts. If not, it
   puts the previous version back.

Good to know about this:

- **Whoever can publish a release in this repository can run code on your portal server** after an
  administrator clicks the button. Protect the GitHub account with MFA. The checksum detects a
  damaged download, not a hijacked GitHub account.
- The button works only while the repository is public.
- Do not want this? Install with `-NoUpdater`. The button then only reports new versions.
- The last versions are kept in `C:\ProgramData\VmPortalUpdate\backup`.
- The helper never replaces itself. If a release changes it, the portal tells you to run the install
  script once.

**By hand:** download the new release and repeat step 4. Never run the install script from an older
folder: that puts the older version back. This is also needed once to get the button
when you come from version 1.2.0 or older.

Install the monthly .NET updates (Hosting Bundle) on the server as usual; the button does not do that.

## Troubleshooting

Run all commands on the portal server, in Windows PowerShell 5.1 as administrator. Start with the
latest messages of the portal; they usually name the cause:

```powershell
Get-WinEvent -FilterHashtable @{LogName='Application'; StartTime=(Get-Date).AddMinutes(-15)} |
  Where-Object ProviderName -match '\.NET|IIS' | Select-Object -First 5 | Format-List TimeCreated, Message
```

After each change in `portal.json`: `Restart-WebAppPool VmPortal`

### The setup script says that a storage does not exist

You probably added a host name, or upper and lower case differ. Give only storage names:
`bash 1-setup-proxmox.sh "ceph-vm cephfs"`. Nothing has been changed yet.

### Making a certificate asks for a smart card

Windows chose the smart card as the place for the key. Click Cancel and add
`-Provider "Microsoft Software Key Storage Provider"`, as in the command in step 2.

### The install script stays at "1. IIS components"

Adding IIS can take several minutes. Click in the window and press Enter once: a click pauses the
console. Nothing after ten minutes? Press Ctrl+C, restart the server and run the script again.

### "The ASP.NET Core 10 Hosting Bundle is missing"

The bundle was installed before IIS, or only the .NET SDK is present. Run the Hosting Bundle installer
again (Repair), then `iisreset`, then the script.

### HTTP error 500.19 or 404.15

These are errors in older versions of the portal (500.19 before 1.3.0, 404.15 in 1.3.0). Install the
latest release. To get past 404.15 without it:

```powershell
& "$env:windir\System32\inetsrv\appcmd.exe" set config "VmPortal" /section:requestFiltering /requestLimits.maxQueryString:8192 /commit:apphost
```

Then open the portal address again. Do not refresh the error page: a sign-in code works only once.

### "No access" after signing in

**The address ends with `?reason=signin`:** the portal could not complete the sign-in. The messages
above tell why.

- `CryptographicException: The system cannot find the file specified`, `Keyset does not exist` or
  `Access is denied`: the portal cannot open the private key of the **Entra certificate**. Either the
  app pool has no read access, or the key is not on this server. This finds out and fixes the first:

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

- `AADSTS700027` or `invalid_client`: the `.cer` of the **Entra certificate** is not uploaded to the
  app registration, or `Entra.CertificateThumbprint` is that of another certificate.
- `AADSTS50011`: the redirect URI in Entra differs from `Portal.PublicUrl` + `/signin-oidc`.

**The address has no `?reason=signin`:** you are signed in, but have no role. Check that your group is
assigned under **Enterprise applications > your app > Users and groups**, that you are a direct member
and that the role values are exactly `Portal.User` and `Portal.Admin`. Then sign in again.

### The groups cannot be found in Entra

App roles are not groups. Roles are listed under the app registration; the groups you still have to
create under **Groups** (step 2, point 5). New groups can take a few minutes to show up.

### The virtualization platform cannot be reached

The portal cannot connect to any host, or does not trust its certificate. This shows for each host
which certificate it uses and whether Windows trusts it:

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

| Result | Meaning and solution |
|---|---|
| `error: None` | The hosts have a certificate that Windows trusts, such as your own wildcard. The **Proxmox CA** is then the wrong one to check with: set `CaCertificatePath` to `""`, see below |
| `RemoteCertificateChainErrors`, issuer "Proxmox Virtual Environment" | The standard certificate of Proxmox. `CaCertificatePath` must point to `pve-root-ca.pem` from this cluster |
| `RemoteCertificateNameMismatch` | The name in `Proxmox.Hosts` is not in the certificate. Use a name that is |
| `FAILED` | DNS or firewall: the portal server must reach port 8006 on all hosts |

To let Windows check the certificates:

```powershell
$f = 'C:\ProgramData\VmPortal\portal.json'
(Get-Content $f -Raw) -replace '("CaCertificatePath"\s*:\s*)"[^"]*"', '$1""' | Set-Content $f -Encoding utf8
Restart-WebAppPool VmPortal
```

The check itself stays on. Renew the certificate on the hosts in time; the portal loses its connection
when it expires.

### The portal cannot sign in to the virtualization platform

The password of `svc-portal@pve` is wrong, or the account has two-factor authentication. Set it again:

```powershell
dotnet C:\inetpub\VmPortal\VmPortal.dll set-secret Proxmox:Password
Restart-WebAppPool VmPortal
```

### The Updates button finds nothing

Choose **Updates > Check again**. "GitHub cannot be reached" means that the firewall blocks the
addresses in step 5. Does the update itself keep waiting? Look at the task "VM portal update" in Task
Scheduler, or run `3-install.ps1` from the latest release again.

## Renewing certificates

Renewing works the same before and after the expiry date. Do it a few weeks early and nobody notices.
The numbers refer to [Which certificate goes where](#which-certificate-goes-where).

| Expired | What you notice | Solution |
|---|---|---|
| 1. Website | The browser warns that the connection is not private and refuses to continue | [A](#a-website-certificate-1) |
| 2. Entra | Nobody can sign in: "No access" with `?reason=signin`. People who are already signed in can go on until their session ends | [B](#b-entra-certificate-2) |
| Entra client secret, if you use one | The same as 2, with `AADSTS7000222` in the messages | [C](#c-entra-client-secret) |
| Certificate on the Proxmox hosts | "The virtualization platform cannot be reached" | [D](#d-certificate-on-the-proxmox-hosts) |

VMs keep running in all cases. Administrators can always use Proxmox itself.

**The portal warns you itself.** Administrators see a block for each certificate at the top right: green
while it is valid, red from two weeks before the expiry date. Click a block for the details. The portal
looks at the certificates that are really in use, so a renewed one shows up by itself within five minutes.
Hosts are numbered in the order of `portal.json`. Only a client secret cannot be shown.

**See all expiry dates in PowerShell** (portal server, Windows PowerShell 5.1 as administrator):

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

A wildcard certificate is often used for both the website and the Proxmox hosts. Then do A **and** D.

### A. Website certificate (1)

On the portal server, as administrator. Put the new `.pfx` in `C:\Temp` first:

```powershell
$new = Import-PfxCertificate -FilePath C:\Temp\website-new.pfx -CertStoreLocation Cert:\LocalMachine\My -Password (Read-Host "Password" -AsSecureString)
Import-Module WebAdministration
(Get-WebBinding -Name VmPortal -Protocol https).AddSslCertificate($new.Thumbprint, 'My')
Remove-Item C:\Temp\website-new.pfx
```

The change works at once, without a restart. Nothing changes in Entra ID or `portal.json`.

### B. Entra certificate (2)

**1. Make a new one**, on the portal server as administrator:

```powershell
$new = New-SelfSignedCertificate -Subject "CN=VM portal Entra $(Get-Date -Format yyyy)" -CertStoreLocation Cert:\LocalMachine\My -Provider "Microsoft Software Key Storage Provider" -KeyAlgorithm RSA -KeyLength 2048 -HashAlgorithm SHA256 -KeyExportPolicy NonExportable -NotAfter (Get-Date).AddYears(2)
Export-Certificate -Cert $new -FilePath "$env:USERPROFILE\Desktop\vmportal-entra-new.cer"
$new.Thumbprint
```

**2. Upload** `vmportal-entra-new.cer` in Entra: **App registrations > your app > Certificates & secrets >
Certificates > Upload certificate**. Leave the old one there for now; both work side by side.

**3. Switch over**, with the thumbprint from step 1. This gives the app pool read access to the new key,
changes `portal.json` and restarts the portal:

```powershell
$thumb = '<thumbprint of the new Entra certificate>'
$cert = Get-Item "Cert:\LocalMachine\My\$thumb" -ErrorAction Stop
$key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
icacls "$env:ProgramData\Microsoft\Crypto\Keys\$($key.Key.UniqueName)" /grant "IIS AppPool\VmPortal:(R)"
$f = 'C:\ProgramData\VmPortal\portal.json'
(Get-Content $f -Raw) -replace '("CertificateThumbprint"\s*:\s*)"[^"]*"', ('$1"' + $thumb + '"') | Set-Content $f -Encoding utf8
Restart-WebAppPool VmPortal
```

**4. Test and clean up.** Sign out and in again. Does that work? Then delete the old certificate in Entra
and on the server:

```powershell
Remove-Item 'Cert:\LocalMachine\My\<thumbprint of the old Entra certificate>' -DeleteKey
```

Put the new expiry date in your calendar.

### C. Entra client secret

Make a new secret under **Certificates & secrets > Client secrets** and copy its **Value**, not the Secret
ID. Then, on the portal server as administrator:

```powershell
dotnet C:\inetpub\VmPortal\VmPortal.dll set-secret Entra:ClientSecret
Restart-WebAppPool VmPortal
```

### D. Certificate on the Proxmox hosts

**Your own certificate, such as a wildcard** (`CaCertificatePath` is `""`). Replace it on every host.
In the Proxmox interface: **host > System > Certificates > Upload Custom Certificate**, with the private
key and the certificate including the intermediate certificates.

Or in the shell of each host, as root. First turn the `.pfx` into the files Proxmox needs; each command
asks for the password of the `.pfx`:

```bash
umask 077
openssl pkcs12 -in website-new.pfx -clcerts -nokeys | openssl x509 > fullchain.pem
openssl pkcs12 -in website-new.pfx -cacerts -nokeys | sed -n '/BEGIN CERT/,/END CERT/p' >> fullchain.pem
openssl pkcs12 -in website-new.pfx -nocerts -nodes | openssl pkey > key.pem
```

Then install them and remove the files, because `key.pem` is not protected:

```bash
pvenode cert set fullchain.pem key.pem --force 1 --restart 1
pvenode cert info
rm website-new.pfx fullchain.pem key.pem
```

`pvenode` restarts only the web interface of that host; VMs keep running. Nothing changes on the portal
server, as long as Windows trusts the issuer of the new certificate.

**The standard certificate of Proxmox** (`CaCertificatePath` points to `pve-root-ca.pem`). Proxmox renews
it by itself during its daily update task, starting two weeks before it expires. Did the CA of the
cluster change too? Then replace the file (3) on the portal server. Show the new one on a host:

```bash
cat /etc/pve/pve-root-ca.pem
```

Save it as `C:\ProgramData\VmPortal\pve-root-ca.pem` and run `Restart-WebAppPool VmPortal`.

## Good to know

- **Theme and language** are chosen at the top right and remembered per browser. Without a choice the
  portal follows the settings of the computer and the browser.
- **Leaving the group:** with both group IDs filled in, a running session ends within about ten
  minutes. Without them it lasts until `SessionHours` is over, so untick the VMs as well if it is
  urgent.
- **Assign people through the groups.** Someone assigned to the app directly is signed out after ten
  minutes when the group IDs are filled in.
- **Reused VM numbers:** a right belongs to the unique identity of a VM. A new VM with an old number
  inherits nothing. After restoring a VM from backup, check its ticks.
- **Tags:** the portal offers the tags that exist in Proxmox and never creates new ones. A tag exists while at
  least one VM has it. To keep a tag available at all times, add it in Proxmox under **Datacenter > Options >
  User Tag Access** to the list of predefined tags. Tags under **Registered Tags** cannot be changed in the portal, because
  that needs `Sys.Modify` on `/`; a VM that has one keeps it.
- **PCI and USB devices** work only through Resource Mappings in Proxmox.
- **Not in the portal:** migration, backup and restore.
- **Console:** "Type text" uses the US keyboard layout.
- **Proxmox logs** always show `svc-portal@pve`. The portal's activity log shows who really did it.

## Maintenance and security

Everything is in `C:\ProgramData\VmPortal`. Include that folder in your backup, and never commit
files from it.

| File | Contents |
|---|---|
| `portal.json` | settings |
| `permissions.json` | rights, limits and fixed values (`.bak` is the previous version) |
| `secrets.json`, `keys` | encrypted secrets, readable on this server only |
| `audit` | activity log, one file per month |

- **Change a secret:** as administrator, run
  `dotnet C:\inetpub\VmPortal\VmPortal.dll set-secret Proxmox:Password` (or `Entra:ClientSecret`)
  and recycle the app pool. Also recycle it after editing `portal.json`.
- **Move to another server:** delete `keys` and `secrets.json` and run step 4 again.
- **Treat the server as a management system.** Whoever controls it can reach every VM the service
  account can.

## Building it yourself

With the .NET 10 SDK and access to nuget.org, `.\scripts\2-build.ps1` creates the `publish` folder
that `3-install.ps1` uses. To publish a release, raise `<Version>` in
`src/VmPortal/VmPortal.csproj`, add `docs/release-notes/v<version>.md` and push to `main`. GitHub
Actions tests it on Windows Server and publishes it when the tests pass.

## Third-party components

- [noVNC](https://github.com/novnc/noVNC) 1.7.0 (MPL-2.0), unmodified, in `src/VmPortal/wwwroot/novnc`
- Microsoft.AspNetCore.Authentication.OpenIdConnect (MIT), through NuGet
