#!/bin/bash
# Run as root on one Proxmox host. Creates the service account and permissions for VM portal.
# Usage: bash 1-setup-proxmox.sh "ceph-vm cephfs"     (the storage the portal may use)
set -euo pipefail
STORAGES="${1:?Give the names of the allowed storage, for example: \"ceph-vm cephfs\"}"
ACCOUNT="svc-portal@pve"

role() { # creates a role, or updates an existing one
  if pveum role list --output-format json | grep -q "\"roleid\":\"$1\""; then pveum role modify "$1" --privs "$2"
  else pveum role add "$1" --privs "$2"; fi
}
for s in $STORAGES; do pvesm status --storage "$s" >/dev/null || { echo "Storage '$s' does not exist."; exit 1; }; done

role VmPortalVM "VM.Audit VM.PowerMgmt VM.Console VM.Snapshot VM.Snapshot.Rollback VM.Allocate VM.Clone VM.Config.CPU VM.Config.Memory VM.Config.Disk VM.Config.Network VM.Config.CDROM VM.Config.HWType VM.Config.Options"
role VmPortalStorage "Datastore.Audit Datastore.AllocateSpace"
role VmPortalNetwork "SDN.Use"
role VmPortalDevices "Mapping.Use"

pveum user list --output-format json | grep -q "\"userid\":\"$ACCOUNT\"" || pveum user add "$ACCOUNT" --comment "VM portal (service account)"
echo "Choose a long, random password (at least 24 characters) and keep it in your password vault."
pveum passwd "$ACCOUNT"

pveum acl modify /vms --users "$ACCOUNT" --roles VmPortalVM
for s in $STORAGES; do pveum acl modify "/storage/$s" --users "$ACCOUNT" --roles VmPortalStorage; done
pveum acl modify /sdn/zones --users "$ACCOUNT" --roles VmPortalNetwork
pveum acl modify /mapping --users "$ACCOUNT" --roles VmPortalDevices

echo; echo "Done. Permissions of the account:"; pveum user permissions "$ACCOUNT"
echo; echo "Save this certificate as pve-root-ca.pem on the portal server:"; echo; cat /etc/pve/pve-root-ca.pem
