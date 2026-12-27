# VM portal

A self-service web portal for **Proxmox VE 9.3** virtual machines, hosted in **IIS** on Windows
Server 2025, with sign-in through **Microsoft Entra ID**. Users see and manage only the VMs an
administrator has ticked for them. Proxmox hosts are never shown to anyone, not even in error
messages.

Same look and controls as the Johnny Bravo apps. Interface in Dutch and English; light and dark
mode follow the system. Dutch manual: [LEESMIJ.md](LEESMIJ.md).

![All VMs](docs/screenshot-vms.png)

| Hardware | Dark mode |
|---|---|
| ![Hardware](docs/screenshot-hardware.png) | ![Dark mode](docs/screenshot-dark.png) |

> **Status:** tested against simulated Proxmox, Entra ID and Microsoft Graph servers, not yet on a
> production cluster. Start with one VM that is allowed to break.

## What it does

| | User | Administrator |
|---|---|---|
| Visible VMs | only the ticked ones | all |
| Start, stop, restart, pause | yes | yes |
| Create, edit, roll back and delete snapshots | yes | yes |
| Add, change and remove hardware | yes | yes |
| Full console in the browser | yes | yes |
| Create, clone and delete VMs | no | yes |
| Rights, limits and activity log | no | yes |

- An Entra group decides who can sign in, and who is a user or an administrator.
- Administrators tick the VMs per user. Withdrawing a right also closes an open console.
- CPU, memory and disk limits per VM are unlimited by default and can be set in the portal.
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
- A TLS certificate for that name, with private key, in `LocalMachine\My`
- Rights in Entra ID to register an app and grant admin consent
- The [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and access to nuget.org on
  the computer where you build (this can be a workstation)

The scripts show their messages in Dutch.

### Step 1: Proxmox

Copy `scripts/1-proxmox-inrichten.sh` to one host and run it as root, with the names of the storage
the portal may use:

```bash
bash 1-proxmox-inrichten.sh "ceph-vm cephfs"
```

Include the storage for VM disks and the one for ISO files. Leave out backup storage. The script
creates the account `svc-portal@pve` and its roles, and asks for a password. Do not enable
two-factor authentication on this account, because the portal could then not sign in.

At the end the script prints the cluster's CA certificate. Save it on the portal server as
`C:\ProgramData\VmPortal\pve-root-ca.pem` (create the folder if needed).

### Step 2: Entra ID

1. **App registrations > New registration**: single tenant, redirect URI of type Web:
   `https://vmportal.example.com/signin-oidc`
2. **Authentication**: add a second redirect URI,
   `https://vmportal.example.com/signout-callback-oidc`. Leave "Access tokens" and "ID tokens" off.
3. **App roles**: create two roles for Users/Groups. The values must be exactly `Portal.User` and
   `Portal.Admin`.
4. **Enterprise applications > your app > Properties**: set "Assignment required" to Yes.
5. **Users and groups**: assign the user group to `Portal.User` and the administrator group to
   `Portal.Admin`. Members of nested groups do not count.
6. **Certificates & secrets**: upload the public part of a certificate (recommended), or create a
   client secret.
7. **API permissions** (recommended): Microsoft Graph, type Application, `GroupMember.Read.All` and
   `User.ReadBasic.All`, with admin consent. Group members are then listed before their first
   sign-in, and a session ends when someone leaves the group. Without these permissions, leave
   `UserGroupId` and `AdminGroupId` empty in step 5.
8. Create a Conditional Access policy that requires MFA for this app.

### Step 3: Build

In PowerShell, in the folder of this repository:

```powershell
Get-ChildItem -Recurse | Unblock-File
.\scripts\2-bouwen.ps1
```

This creates a `publish` folder. If you built on a workstation, copy the whole repository folder,
including `publish`, to the server.

### Step 4: Prepare the server

1. Install IIS: `Install-WindowsFeature Web-Server, Web-WebSockets, Web-Mgmt-Console`
2. Then install the **ASP.NET Core 10 Hosting Bundle** from the
   [.NET download page](https://dotnet.microsoft.com/download/dotnet/10.0) and run `iisreset`.
   The order matters.
3. Check that `pve-root-ca.pem` from step 1 is in `C:\ProgramData\VmPortal`.

### Step 5: Install

In Windows PowerShell 5.1, as administrator:

```powershell
.\scripts\3-installeren.ps1 -HostName vmportal.example.com -TlsThumbprint <thumbprint>
```

The script creates the site and app pool, then opens `portal.json` in Notepad. Fill in:

| Setting | Value |
|---|---|
| `Portal.PublicUrl` | the exact address, `https://` included, without a path |
| `Portal.SessionHours` | how long a sign-in stays valid |
| `Entra.TenantId`, `Entra.ClientId` | from the app registration |
| `Entra.CertificateThumbprint` | thumbprint of the Entra certificate; leave empty when using a client secret |
| `Entra.UserGroupId`, `Entra.AdminGroupId` | object IDs of the two groups, or both empty |
| `Proxmox.Hosts` | all hosts, by a name that is in their certificate; the portal fails over between them |
| `Proxmox.CaCertificatePath` | path of `pve-root-ca.pem` |

Save and close Notepad. The script then asks for the Proxmox password and, if you use one, the
client secret. Both are stored encrypted, never in `portal.json`.

Using a certificate for Entra? Import it with its private key into `LocalMachine\My` and give
`IIS AppPool\VmPortal` read access to the key (`certlm.msc` > All Tasks > Manage Private Keys).
Then recycle the app pool.

### Step 6: Firewall

| From | To | Port |
|---|---|---|
| Users | Portal | 443 |
| Portal | all Proxmox hosts | 8006 |
| Portal | `login.microsoftonline.com`, `graph.microsoft.com` | 443 |
| Users | Proxmox hosts | closed |

### Step 7: Check

1. Sign in as an administrator. You see all VMs.
2. Under **Users**, tick the test VM for a test user.
3. Sign in as that user. Only the test VM is visible.
4. Try start, stop, snapshot, rollback, adding a disk and the console.
5. Withdraw the right while the console is open. It closes within about ten seconds.

If the portal does not start, look in Event Viewer > Windows Logs > Application, for the sources
".NET Runtime" and "IIS AspNetCore Module V2".

## Updating

Get the new version, then repeat step 3 and step 5. Settings, rights and the log are kept. Also do
this after the monthly .NET updates, so that the sign-in library is updated too.

## Good to know

- **Leaving the group:** with both group IDs filled in, a running session ends within about ten
  minutes. Without them it lasts until `SessionHours` is over, so untick the VMs as well if it is
  urgent.
- **Assign people through the groups.** Someone assigned to the app directly is signed out after ten
  minutes when the group IDs are filled in.
- **Reused VM numbers:** a right belongs to the unique identity of a VM. A new VM with an old number
  inherits nothing. After restoring a VM from backup, check its ticks.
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
| `permissions.json` | rights and limits (`.bak` is the previous version) |
| `secrets.json`, `keys` | encrypted secrets, readable on this server only |
| `audit` | activity log, one file per month |

- **Change a secret:** as administrator, run
  `dotnet C:\inetpub\VmPortal\VmPortal.dll set-secret Proxmox:Password` (or `Entra:ClientSecret`)
  and recycle the app pool. Also recycle it after editing `portal.json`.
- **Move to another server:** delete `keys` and `secrets.json` and run step 5 again.
- **Treat the server as a management system.** Whoever controls it can reach every VM the service
  account can.

## Third-party components

- [noVNC](https://github.com/novnc/noVNC) 1.7.0 (MPL-2.0), unmodified, in `src/VmPortal/wwwroot/novnc`
- Microsoft.AspNetCore.Authentication.OpenIdConnect (MIT), through NuGet
