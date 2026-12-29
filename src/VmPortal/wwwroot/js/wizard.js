import { h, api, toast, follow } from './lib.js';
import { _, locale } from './i18n.js';

const KINDS = [['linux', 'Linux'], ['windows', 'Microsoft Windows'], ['other', _('Anders')]];
const VERSIONS = { linux: [['l26', '7.x - 2.6 Kernel']], windows: [['win11', '11/2022/2025'], ['win10', '10/2016/2019']], other: [['other', _('Anders')]] };
// The same defaults as Proxmox itself uses for each operating system.
const system = os => ({ display: '', scsiController: 'virtio-scsi-single', ...(os === 'win11' ? { machine: 'q35', bios: 'ovmf', efi: true, tpm: true } : { machine: 'pc', bios: 'seabios', efi: false, tpm: false }) });
const newDisk = () => ({ sizeGb: null, cache: 'none', discard: true, ioThread: true, backup: true });
const NAME = /^(?=.{1,63}$)[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?)*$/;

/** Creates a VM step by step. Next works only when everything in the step is valid; the server checks it all again. */
export async function createVm(done) {
  let c; try { c = await api('GET', '/create-choices'); } catch (e) { return toast(e.message, 'failed'); }
  const v = { name: '', kind: '', osType: '', iso: '', virtioIso: '', ...system(), disks: [newDisk()], sockets: 1, cores: null, cpuType: 'x86-64-v2-AES', gb: null, vlan: '', start: true };
  const lim = c.limits ?? {}, whole = (n, min, max) => Number.isInteger(n) && n >= min && n <= max, text = n => n.toLocaleString(locale, { maximumFractionDigits: 2 });
  let at = 0, touched = false, dialog;

  const label = (t, i, hint) => h('label', {}, t, i, hint && h('small', {}, hint));
  const set = (o, k, f) => e => { o[k] = f ? f(e.target.value) : e.target.value; touched = true; check(); };
  const box = (t, k, o = v, hint) => h('label', { className: 'check' }, h('input', { type: 'checkbox', checked: o[k], onchange: e => { o[k] = e.target.checked; touched = true; check(); } }), h('span', {}, t, hint && h('small', {}, hint)));
  const fixedBox = t => h('label', { className: 'check' }, h('input', { type: 'checkbox', checked: true, disabled: true }), h('span', {}, t));
  const fixed = (t, x) => label(t, h('input', { value: x, disabled: true }));
  const pick = (t, k, list, { o = v, empty, after, hint } = {}) => label(t, h('select', { required: !!empty, onchange: e => { o[k] = e.target.value; touched = true; after?.(); check(); } },
    empty && h('option', { value: '', selected: !o[k] }, empty), list.map(x => { const [id, s] = Array.isArray(x) ? x : [x, x]; return h('option', { value: id, selected: String(o[k]) === String(id) }, s); })), hint);
  const number = (t, k, min, max, { o = v, step = 1, hint } = {}) => label(t, h('input', { type: 'number', min, max, step, required: true, value: o[k] ?? '', oninput: set(o, k, x => x === '' ? null : Number(x)) }), hint);
  const max = (n, unit) => n ? _('Maximaal {0} {1}', text(n), unit) : undefined;
  const total = () => v.disks.reduce((s, d) => s + (d.sizeGb ?? 0), 0);
  const windows = () => v.kind === 'windows';
  const isos = first => { const l = c.isos.map(i => [i.id, i.text]); return first ? [...l.filter(i => /virtio/i.test(i[1])), ...l.filter(i => !/virtio/i.test(i[1]))] : l; };

  const steps = [
    { title: _('Algemeen'), ok: () => NAME.test(v.name), draw: () => [
      label(_('Naam') + ' *', h('input', { value: v.name, required: true, maxLength: 63, autocomplete: 'off', oninput: set(v, 'name', x => x.trim()) }), _('Letters, cijfers, streepjes en punten')),
      fixed('VM ID', _('Wordt automatisch gekozen')), fixed('Host', _('De minst belaste host')), fixedBox(_('Toevoegen aan High Availability (HA)')),
      c.left != null && h('p', { className: 'all' }, c.left === 1 ? _('Je kunt deze maand nog 1 VM aanmaken.') : _("Je kunt deze maand nog {0} VM's aanmaken.", c.left)),
      h('p', { className: 'all' }, _('Zet de VM later altijd uit met Afsluiten in de portal. Sluit je hem in de VM zelf af, dan start HA hem weer op.'))] },
    { title: _('Besturingssysteem'), ok: () => v.osType && v.iso && (!windows() || v.virtioIso), draw: () => [
      pick(_('Type') + ' *', 'kind', KINDS, { empty: _('Kies…'), after: () => { v.osType = VERSIONS[v.kind]?.length === 1 ? VERSIONS[v.kind][0][0] : ''; v.virtioIso = ''; Object.assign(v, system(v.osType)); draw(); } }),
      pick(_('Versie') + ' *', 'osType', VERSIONS[v.kind] ?? [], { empty: _('Kies…'), after: () => Object.assign(v, system(v.osType)) }),
      fixed(_('ISO-opslag'), c.isoStorage), pick(_('Installatie-ISO') + ' *', 'iso', isos(), { empty: _('Kies…') }),
      windows() && fixedBox(_('Extra cd-station voor VirtIO-drivers')), windows() && pick(_('ISO met VirtIO-drivers') + ' *', 'virtioIso', isos(true), { empty: _('Kies…') }),
      windows() && h('p', { className: 'all' }, _('Ziet Windows tijdens de installatie geen schijf? Kies dan "Load driver" en laad de driver "vioscsi" van het tweede cd-station.'))] },
    { title: _('Systeem'), ok: () => true, draw: () => [
      pick(_('Beeldscherm'), 'display', [['', _('Standaard')], ['std', _('Standaard VGA')], ['virtio', 'VirtIO-GPU'], ['virtio-gl', _('VirtIO-GPU met 3D')], 'qxl', 'vmware', 'cirrus', ['serial0', _('Seriële terminal')]]),
      pick(_('SCSI-controller'), 'scsiController', [['virtio-scsi-single', 'VirtIO SCSI single'], ['virtio-scsi-pci', 'VirtIO SCSI'], ['lsi', 'LSI 53C895A'], ['megasas', 'MegaRAID SAS'], ['pvscsi', 'VMware PVSCSI']]),
      pick(_('Machinetype'), 'machine', [['pc', 'i440fx'], ['q35', 'q35']]),
      pick('BIOS', 'bios', [['seabios', 'SeaBIOS'], ['ovmf', 'OVMF (UEFI)']], { after: () => { v.efi = v.bios === 'ovmf'; draw(); } }),
      v.bios === 'ovmf' ? box(_('EFI-schijf toevoegen'), 'efi', v, _('Met Secure Boot-sleutels, op {0}', c.diskStorage)) : h('span'), box(_('TPM 2.0 toevoegen'), 'tpm', v, _('Op {0}', c.diskStorage)),
      fixedBox('QEMU agent'), v.osType === 'win11' && (!v.tpm || !v.efi) && h('p', { className: 'all' }, _('Windows 11 heeft UEFI, een EFI-schijf en TPM 2.0 nodig.'))] },
    { title: _('Schijven'), ok: () => v.disks.every(d => whole(d.sizeGb, 1, 131072)) && (!lim.maxDiskGb || total() <= lim.maxDiskGb), draw: () => [
      h('div', { className: 'all' }, v.disks.map((d, i) => h('div', { className: 'disk' }, h('div', { className: 'top' }, h('strong', {}, 'scsi' + i), v.disks.length > 1 && h('button', { type: 'button', className: 'btn mini', onclick: () => { v.disks.splice(i, 1); draw(); } }, _('Verwijderen'))),
        h('div', { className: 'grid' }, number(_('Grootte (GB)') + ' *', 'sizeGb', 1, 131072, { o: d, hint: i === 0 && v.osType === 'win11' ? _('Windows 11 vraagt minimaal 64 GB') : undefined }), pick('Cache', 'cache', [['none', _('Geen (standaard)')], 'writeback', 'writethrough', 'directsync', 'unsafe'], { o: d }),
          box('Discard', 'discard', d), box('IO thread', 'ioThread', d), box(_('Meenemen in back-up van het platform'), 'backup', d), fixedBox('SSD emulation')))),
        h('div', { className: 'bar' }, v.disks.length < 31 && h('button', { type: 'button', className: 'btn', onclick: () => { v.disks.push(newDisk()); draw(); } }, _('Schijf toevoegen'))),
        h('p', {}, _('Alle schijven: SCSI, op {0}.', c.diskStorage), ' ', lim.maxDiskGb && _('Samen maximaal {0} GB.', text(lim.maxDiskGb))))] },
    { title: 'CPU', ok: () => whole(v.sockets, 1, 4) && whole(v.cores, 1, 512) && (!lim.maxCores || v.sockets * v.cores <= lim.maxCores), draw: () => [
      number('Sockets *', 'sockets', 1, 4), number(_('Cores per socket') + ' *', 'cores', 1, 512), pick('Type', 'cpuType', c.cpuTypes.includes('x86-64-v2-AES') ? [['x86-64-v2-AES', 'x86-64-v2-AES (' + _('standaard') + ')'], ...c.cpuTypes.filter(t => t !== 'x86-64-v2-AES')] : c.cpuTypes),
      h('p', { className: 'all', id: 'wiz-total' })] },
    { title: _('Geheugen'), ok: () => v.gb >= 0.25 && v.gb * 4 % 1 === 0 && v.gb <= 4096 && (!lim.maxMemoryMb || v.gb * 1024 <= lim.maxMemoryMb), draw: () => [number(_('Geheugen (GB)') + ' *', 'gb', 0.25, 4096, { step: 0.25, hint: max(lim.maxMemoryMb && lim.maxMemoryMb / 1024, 'GB') })] },
    { title: _('Netwerk'), ok: () => c.vlans.includes(Number(v.vlan)), draw: () => [
      pick('VLAN *', 'vlan', c.vlans.map(String), { empty: _('Kies…') }), fixed(_('Netwerk'), c.bridge), fixed(_('Type kaart'), 'VirtIO'), fixed('MTU', _('Zelfde als het netwerk')), fixed(_('MAC-adres'), _('Wordt automatisch gekozen')), fixedBox(_('Firewall van het platform gebruiken'))] },
    { title: _('Controleren'), ok: () => true, draw: () => {
      const file = i => i.split('/').pop(), rows = [[_('Naam'), v.name], [_('Besturingssysteem'), `${KINDS.find(k => k[0] === v.kind)[1]}, ${VERSIONS[v.kind].find(x => x[0] === v.osType)[1]}`], [_('Installatie-ISO'), file(v.iso)], windows() && [_('ISO met VirtIO-drivers'), file(v.virtioIso)],
        [_('Systeem'), [v.machine === 'pc' ? 'i440fx' : 'q35', v.bios === 'ovmf' ? 'UEFI' : 'BIOS', v.efi && _('EFI-schijf'), v.tpm && 'TPM 2.0'].filter(Boolean).join(', ')], [_('Schijven'), v.disks.map(d => text(d.sizeGb) + ' GB').join(' + ') + ', ' + c.diskStorage],
        ['CPU', `${v.sockets * v.cores} cores (${v.sockets} × ${v.cores}), ${v.cpuType}`], [_('Geheugen'), text(v.gb) + ' GB'], [_('Netwerk'), `${c.bridge}, VLAN ${v.vlan}`], ['High Availability', _('Ja')]];
      return [h('table', { className: 'all' }, h('tbody', {}, rows.filter(Boolean).map(([a, b]) => h('tr', {}, h('td', {}, h('strong', {}, a)), h('td', { className: 'wrap' }, b))))), box(_('Starten na het aanmaken'), 'start')];
    } },
  ];

  const err = h('p', { className: 'err', role: 'alert', hidden: true }), body = h('div', { className: 'grid step' }), name = h('span', { className: 'muted small', 'aria-live': 'polite' }), bars = h('div', { className: 'steps', 'aria-hidden': 'true' });
  const back = h('button', { type: 'button', className: 'btn', onclick: () => { at--; draw(true); } }, _('Vorige')), next = h('button', { className: 'btn primary' });
  function check() {
    next.disabled = !steps[at].ok();
    const t = document.getElementById('wiz-total');
    if (t) t.textContent = _('Samen {0} cores.', (v.sockets ?? 0) * (v.cores ?? 0)) + (lim.maxCores ? ' ' + max(lim.maxCores, 'cores') + '.' : '');
  }
  function draw(move) {
    const s = steps[at];
    name.textContent = _('Stap {0} van {1}: {2}', at + 1, steps.length, s.title);
    bars.replaceChildren(...steps.map((x, i) => h('i', { className: i <= at ? 'on' : '' })));
    body.replaceChildren(...s.draw().flat().filter(Boolean));
    back.disabled = at === 0; next.textContent = at === steps.length - 1 ? _('Aanmaken') : _('Volgende'); err.hidden = true;
    check();
    if (move) (body.querySelector('input:not(:disabled),select:not(:disabled)') ?? next).focus();
  }
  const leave = () => !touched || confirm(_('De ingevulde gegevens gaan verloren. Toch sluiten?'));
  dialog = h('dialog', { className: 'wide wiz', 'aria-label': _('VM aanmaken') }, h('form', { noValidate: true, onsubmit: async e => {
    e.preventDefault();
    if (next.disabled) return;
    if (at < steps.length - 1) { at++; return draw(true); }
    next.disabled = back.disabled = true;
    const { kind, gb, vlan, ...rest } = v;
    try { const t = await api('POST', '/vms', { ...rest, memoryMb: Math.round(gb * 1024), vlan: Number(vlan) }); dialog.close(); done?.(); follow(t, done); }
    catch (x) { err.textContent = x.message; err.hidden = false; next.disabled = back.disabled = false; }
  } }, h('div', { className: 'top' }, h('h2', {}, _('VM aanmaken')), name), bars, body, err,
    h('div', { className: 'actions' }, h('button', { type: 'button', className: 'btn', onclick: () => leave() && dialog.close() }, _('Annuleren')), back, next)));
  dialog.addEventListener('cancel', e => { if (!leave()) e.preventDefault(); });
  dialog.addEventListener('close', () => dialog.remove());
  document.body.append(dialog);
  dialog.showModal();
  draw(true);
}
