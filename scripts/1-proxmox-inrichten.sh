#!/bin/bash
# Uitvoeren als root op één Proxmox-host. Maakt het serviceaccount en de rechten voor VM portal aan.
# Gebruik: bash 1-proxmox-inrichten.sh "ceph-vm cephfs"     (de opslag die de portal mag gebruiken)
set -euo pipefail
STORAGES="${1:?Geef de namen van de toegestane opslag op, bijvoorbeeld: \"ceph-vm cephfs\"}"
ACCOUNT="svc-portal@pve"

role() { # maakt een rol aan, of werkt een bestaande rol bij
  if pveum role list --output-format json | grep -q "\"roleid\":\"$1\""; then pveum role modify "$1" --privs "$2"
  else pveum role add "$1" --privs "$2"; fi
}
for s in $STORAGES; do pvesm status --storage "$s" >/dev/null || { echo "Opslag '$s' bestaat niet."; exit 1; }; done

role VmPortalVM "VM.Audit VM.PowerMgmt VM.Console VM.Snapshot VM.Snapshot.Rollback VM.Allocate VM.Clone VM.Config.CPU VM.Config.Memory VM.Config.Disk VM.Config.Network VM.Config.CDROM VM.Config.HWType VM.Config.Options"
role VmPortalStorage "Datastore.Audit Datastore.AllocateSpace"
role VmPortalNetwork "SDN.Use"
role VmPortalDevices "Mapping.Use"

pveum user list --output-format json | grep -q "\"userid\":\"$ACCOUNT\"" || pveum user add "$ACCOUNT" --comment "VM portal (serviceaccount)"
echo "Kies een lang, willekeurig wachtwoord (minimaal 24 tekens) en bewaar het in je wachtwoordkluis."
pveum passwd "$ACCOUNT"

pveum acl modify /vms --users "$ACCOUNT" --roles VmPortalVM
for s in $STORAGES; do pveum acl modify "/storage/$s" --users "$ACCOUNT" --roles VmPortalStorage; done
pveum acl modify /sdn/zones --users "$ACCOUNT" --roles VmPortalNetwork
pveum acl modify /mapping --users "$ACCOUNT" --roles VmPortalDevices

echo; echo "Klaar. Rechten van het account:"; pveum user permissions "$ACCOUNT"
echo; echo "Bewaar dit certificaat als pve-root-ca.pem op de portalserver:"; echo; cat /etc/pve/pve-root-ca.pem
