import { h, api, toast, gb, form, follow, vlanText } from './lib.js';
import { _, locale } from './i18n.js';

const parse = v => { const [first, ...rest] = (v ?? '').split(','); return { first, o: Object.fromEntries((first.includes('=') ? [first, ...rest] : rest).map(p => { const i = p.indexOf('='); return [p.slice(0, i), p.slice(i + 1)]; })) }; };
const BUS = [['scsi', _('SCSI (aanbevolen)')], ['virtio', 'VirtIO'], ['sata', 'SATA'], ['ide', 'IDE']];
const MODELS = [['virtio', _('VirtIO (aanbevolen)')], ['e1000e', 'Intel E1000E'], ['e1000', 'Intel E1000'], ['vmxnet3', 'VMware vmxnet3'], ['rtl8139', 'Realtek RTL8139']];
const CACHE = [['writeback', _('Writeback (standaard)')], ['none', _('Geen')]];
const isDrive = k => /^(scsi|sata|virtio|ide)\d+$/.test(k), num = k => k.replace(/\d+$/, m => m.padStart(3, '0'));

export async function hardware(body, id, ok, changed) {
  const url = `/vms/${id}/hardware`;
  body.replaceChildren(h('p', { className: 'muted' }, _('Laden…')));
  let hw, choices;
  const val = k => { const i = hw.items.find(x => x.key === k); return i && !i.delete ? i.pending ?? i.value : undefined; };
  const act = async o => {
    try { const t = await form({ ...o, submit: v => o.submit({ ...v, digest: hw.digest }) }); if (t) { load(); follow(t, () => { if (ok()) { load(); changed(); } }); } } catch (e) { toast(e.message, 'failed'); }
  };
  const pick = async fn => { try { choices ??= await api('GET', url + '/choices'); fn(choices); } catch (e) { toast(e.message, 'failed'); } };
  const storages = c => c.storages.map(s => [s.id, _('{0} – {1} vrij', s.id, gb(s.free))]);
  const isos = c => [['', _('Leeg (geen schijf)')], ...c.isos.map(i => [i.id, i.text])];

  async function load() {
    let r; try { r = await api('GET', url); } catch (e) { return ok() && body.replaceChildren(h('div', { className: 'msg bad' }, e.message)); }
    if (!ok()) return;
    hw = r; draw();
  }
  const pend = (...keys) => keys.map(k => hw.items.find(i => i.key === k)).filter(i => i && (i.delete || i.pending !== null)).map(i => h('div', { className: 'pend' }, i.delete ? _('Wordt verwijderd na een herstart ') : _('Actief na afsluiten en starten '),
    h('button', { className: 'link', onclick: () => act({ title: _('Wijziging terugdraaien'), intro: _('De wachtende wijziging van {0} vervalt.', i.key), ok: _('Terugdraaien'), submit: () => api('POST', `${url}/revert/${i.key}`) }) }, _('terugdraaien'))));
  const row = (label, text, keys, ...buttons) => h('tr', {}, h('td', {}, h('strong', {}, label)), h('td', { className: 'wrap' }, text, pend(...keys)), h('td', { className: 'acts' }, buttons));
  const btn = (t, fn, cls = '') => h('button', { className: 'btn mini ' + cls, onclick: fn }, t);
  const del = (key, what, intro) => btn(_('Verwijderen'), () => act({ title: _('{0} verwijderen', what), intro, ok: _('Verwijderen'), danger: true, submit: v => api('DELETE', `${url}/${key}?digest=${v.digest}`) }), 'danger');
  const card = (title, rows, ...buttons) => h('div', { className: 'card' }, h('div', { className: 'ch' }, h('h2', {}, title), buttons), rows.length ? h('table', { className: 'hw' }, h('tbody', {}, rows)) : h('div', { className: 'empty' }, _('Niets aanwezig')));

  function draw() {
    const keys = hw.items.map(i => i.key).sort((a, b) => num(a) < num(b) ? -1 : 1);
    const raw = k => hw.items.find(i => i.key === k).pending ?? hw.items.find(i => i.key === k).value ?? '';
    const sockets = Number(val('sockets') ?? 1), cores = Number(val('cores') ?? 1), cpu = parse(val('cpu')), type = cpu.o.cputype ?? (cpu.first.includes('=') ? '' : cpu.first);
    const mem = Number((val('memory') ?? '512').replace('current=', '')), balloon = val('balloon');
    const drives = keys.filter(isDrive), disks = drives.filter(k => !raw(k).includes('media=cdrom')), cds = drives.filter(k => raw(k).includes('media=cdrom'));
    const extra = keys.filter(k => /^(hostpci|usb|serial)\d+$|^(rng0|efidisk0|tpmstate0)$/.test(k)), nets = keys.filter(k => /^net\d+$/.test(k)), unused = keys.filter(k => k.startsWith('unused'));

    body.replaceChildren(
      card(_('Processor en geheugen'), [
        row('CPU', `${sockets * cores} cores (${sockets} × ${cores})${type ? ', type ' + type : ''}`, ['sockets', 'cores', 'cpu'], btn(_('Wijzigen'), () => act({
          title: _('CPU wijzigen'), fields: [{ name: 'sockets', label: 'Sockets', type: 'number', min: 1, max: 4, value: sockets, required: true }, { name: 'cores', label: 'Cores per socket', type: 'number', min: 1, max: 512, value: cores, required: true },
            { name: 'type', label: 'Type', type: 'select', value: type, options: [...new Set([type, 'x86-64-v2-AES', 'x86-64-v3', 'x86-64-v4', 'host', 'kvm64'])].map(t => [t, t || _('Standaard')]) }], submit: v => api('PUT', url + '/cpu', v) }))),
        row(_('Geheugen'), `${(mem / 1024).toLocaleString(locale, { maximumFractionDigits: 2 })} GB${balloon && balloon !== '0' && Number(balloon) < mem ? _(' (minimaal {0} MB)', balloon) : ''}`, ['memory', 'balloon'], btn(_('Wijzigen'), () => act({
          title: _('Geheugen wijzigen'), fields: [{ name: 'gb', label: _('Geheugen (GB)'), type: 'number', min: 0.25, step: 0.25, value: mem / 1024, required: true }], submit: v => api('PUT', url + '/memory', { memoryMb: Math.round(v.gb * 1024), digest: v.digest }) })))]),

      card(_('Schijven'), [...disks.map(k => {
        const { first, o } = parse(raw(k));
        return row(k, `${_('{0} op {1}', o.size ?? '?', first.split(':')[0])}${o.backup === '0' ? _(', niet in back-up') : ''}`, [k],
          btn(_('Vergroten'), () => act({ title: _('Schijf {0} vergroten', k), intro: _('Nu {0}. Verkleinen kan niet. Vergroot daarna ook de partitie in het besturingssysteem.', o.size), ok: _('Vergroten'), fields: [{ name: 'addGb', label: _('Erbij (GB)'), type: 'number', min: 1, value: 10, required: true }], submit: v => api('PUT', `${url}/disks/${k}`, v) })),
          btn(_('Opties'), () => act({ title: _('Schijf {0}', k), fields: [{ name: 'cache', label: 'Cache', type: 'select', value: o.cache ?? 'none', options: add1(CACHE, o.cache) }, { name: 'discard', label: _('Discard (vrije ruimte teruggeven)'), type: 'checkbox', value: o.discard === 'on' }, { name: 'ssd', label: _('Als SSD aanbieden'), type: 'checkbox', value: o.ssd === '1' }, { name: 'backup', label: _('Meenemen in back-up van het platform'), type: 'checkbox', value: o.backup !== '0' }], submit: v => api('PUT', `${url}/disks/${k}`, { addGb: 0, ...v }) })),
          del(k, _('Schijf {0}', k), _('De schijf wordt losgekoppeld. De gegevens blijven staan onder "losgekoppeld", totdat je ze daar wist.')));
      }), ...unused.map(k => row(_('Losgekoppeld'), raw(k), [k],
        btn(_('Koppelen'), () => act({ title: _('Schijf koppelen'), ok: _('Koppelen'), fields: [{ name: 'bus', label: _('Aansluiting'), type: 'select', options: BUS, value: 'scsi' }], submit: v => api('POST', url + '/disks/attach', { unused: k, ...v }) })),
        btn(_('Wissen'), () => act({ title: _('Schijf definitief wissen'), intro: _('Alle gegevens op {0} worden gewist. Dit kan niet ongedaan worden gemaakt.', raw(k)), ok: _('Definitief wissen'), danger: true, submit: v => api('DELETE', `${url}/${k}?digest=${v.digest}`) }), 'danger')))],
        h('button', { className: 'btn', onclick: () => pick(c => act({ title: _('Schijf toevoegen'), ok: _('Toevoegen'), fields: [{ name: 'sizeGb', label: _('Grootte (GB)'), type: 'number', min: 1, value: 32, required: true }, { name: 'storage', label: _('Opslag'), type: 'select', options: storages(c) }, { name: 'bus', label: _('Aansluiting'), type: 'select', options: BUS, value: 'scsi' }, { name: 'cache', label: 'Cache', type: 'select', options: CACHE, value: 'writeback' }, { name: 'discard', label: _('Discard (vrije ruimte teruggeven)'), type: 'checkbox', value: true }, { name: 'ssd', label: _('Als SSD aanbieden'), type: 'checkbox', value: false }], submit: v => api('POST', url + '/disks', v) })) }, _('Schijf toevoegen'))),

      card(_('Netwerk'), nets.map(k => {
        const { o } = parse(raw(k)), model = MODELS.map(m => m[0]).find(m => m in o || raw(k).split(',')[0] === m) ?? 'virtio';
        return row(k, `${o.bridge ?? _('geen netwerk')}${o.tag ? ', VLAN ' + vlanText(o.tag, hw.vlanNames) : ''}, ${o[model] ?? ''}${o.link_down === '1' ? _(' – kabel los') : ''}`, [k],
          btn(_('Wijzigen'), () => pick(c => act({ title: _('Netwerkkaart {0}', k), fields: netFields(c, { model, bridge: o.bridge, vlan: o.tag, firewall: o.firewall === '1', disconnected: o.link_down === '1' }), submit: v => api('PUT', `${url}/nets/${k}`, v) }))), del(k, _('Netwerkkaart {0}', k), _('De VM verliest deze netwerkverbinding.')));
      }), h('button', { className: 'btn', onclick: () => pick(c => act({ title: _('Netwerkkaart toevoegen'), ok: _('Toevoegen'), fields: netFields(c, { firewall: true }), submit: v => api('POST', url + '/nets', v) })) }, _('Netwerkkaart toevoegen'))),

      card(_('Cd-stations en apparaten'), [...cds.map(k => {
        const f = parse(raw(k)).first;
        return row(_('Cd-station {0}', k), f === 'none' ? _('Leeg') : f.split('/').pop(), [k], btn(_('Cd wisselen'), () => pick(c => act({ title: _('Cd wisselen'), fields: [{ name: 'iso', label: _('ISO-bestand'), type: 'select', options: isos(c), value: f === 'none' ? '' : f }], submit: v => api('PUT', `${url}/cd/${k}`, v) }))), del(k, _('Cd-station {0}', k)));
      }), ...extra.map(k => row(({ hostpci: _('PCI-apparaat'), usb: _('USB-apparaat'), serial: _('Seriële poort'), rng: _('Randomgenerator'), efidisk: _('EFI-schijf'), tpmstate: 'TPM' })[k.replace(/\d+$/, '')], raw(k), [k], del(k, k, /^(efidisk|tpmstate)/.test(k) ? _('Let op: de VM start hierna misschien niet meer op. Bij BitLocker heb je de herstelsleutel nodig.') : undefined)))],
        h('button', { className: 'btn', onclick: () => pick(add) }, _('Apparaat toevoegen'))),

      card(_('Opties'), [
        row(_('Naam'), val('name') ?? '–', ['name']), row(_('Opstartvolgorde'), (val('boot') ?? '').replace('order=', '').split(';').join(', ') || _('Standaard'), ['boot'], btn(_('Wijzigen'), () => act({
          title: _('Opstartvolgorde'), intro: _('Zet de onderdelen in volgorde, gescheiden door een komma. Laat weg wat niet mag opstarten.'), fields: [{ name: 'order', label: _('Volgorde'), value: (val('boot') ?? '').replace('order=', '').split(';').join(', '), hint: _('Beschikbaar: {0}', [...drives, ...nets].join(', ')) }], submit: v => api('PUT', url + '/options', { bootOrder: v.order.split(/[,;\s]+/).filter(Boolean), digest: v.digest }) }))),
        row(_('Beeldscherm'), val('vga') ?? _('Standaard'), ['vga']), row(_('Firmware en machine'), `${val('bios') === 'ovmf' ? 'UEFI' : 'BIOS'}, ${val('machine') ?? _('standaard')}`, ['bios', 'machine']), row(_('SCSI-controller'), val('scsihw') === 'virtio-scsi-single' ? 'VirtIO SCSI single' : val('scsihw') ?? _('standaard'), ['scsihw']),
        row(_('Start mee met het platform'), val('onboot') === '1' ? _('Ja') : _('Nee'), ['onboot']), row('Guest agent', /^(1|enabled=1)/.test(val('agent') ?? '') ? _('Aan') : _('Uit'), ['agent'])],
        h('button', { className: 'btn', onclick: options }, _('Opties wijzigen'))));
  }
  // Users see only what an administrator allows, plus what the card already has.
  const add1 = (list, v) => v === undefined || list.some(x => (Array.isArray(x) ? x[0] : x) === v) ? list : [v, ...list];
  const netFields = (c, v) => [{ name: 'bridge', label: _('Netwerk'), type: 'select', options: add1(c.bridges, v.bridge), value: v.bridge },
    c.vlans ? { name: 'vlan', label: 'VLAN', type: 'select', number: true, options: [...('bridge' in v && !v.vlan ? [['', _('Geen VLAN')]] : []), ...add1(c.vlans.map(String), v.vlan).map(x => [x, vlanText(x, hw.vlanNames)])], value: v.vlan } : { name: 'vlan', label: 'VLAN', type: 'number', min: 1, max: 4094, value: v.vlan, hint: [_('Leeg = geen VLAN'), ...Object.keys(hw.vlanNames).map(x => vlanText(x, hw.vlanNames))].join(' · ') },
    { name: 'model', label: _('Type kaart'), type: 'select', options: MODELS.filter(m => !c.models || c.models.includes(m[0]) || m[0] === v.model), value: v.model }, { name: 'firewall', label: _('Firewall van het platform gebruiken'), type: 'checkbox', value: v.firewall }, { name: 'disconnected', label: _('Kabel los (niet verbonden)'), type: 'checkbox', value: v.disconnected }];

  async function add(c) {
    let type;
    const got = await form({ title: _('Apparaat toevoegen'), ok: _('Verder'), fields: [{ name: 'type', label: _('Soort'), type: 'select', options: [['cdrom', _('Cd-station')], ...(c.pci.length ? [['pci', _('PCI-apparaat (bijv. GPU)')]] : []), ...(c.usb.length ? [['usb', _('USB-apparaat')]] : []), ['tpm', 'TPM 2.0'], ['efi', _('EFI-schijf')], ['serial', _('Seriële poort')], ['rng', _('Randomgenerator')]] }], submit: async v => { type = v.type; } });
    if (!got) return;
    const map = l => l.map(x => [x.id, x.text ? `${x.id} – ${x.text}` : x.id]);
    const fields = { cdrom: [{ name: 'id', label: _('ISO-bestand'), type: 'select', options: isos(c) }], pci: [{ name: 'id', label: _('Apparaat'), type: 'select', options: map(c.pci) }], usb: [{ name: 'id', label: _('Apparaat'), type: 'select', options: map(c.usb) }], tpm: [{ name: 'storage', label: _('Opslag'), type: 'select', options: storages(c) }], efi: [{ name: 'storage', label: _('Opslag'), type: 'select', options: storages(c) }] }[type] ?? [];
    act({ title: _('Apparaat toevoegen'), ok: _('Toevoegen'), fields, submit: v => api('POST', url + '/devices', { type, ...v }) });
  }
  function options() {
    const vga = parse(val('vga')), now = { name: val('name') ?? '', description: val('description') ?? '', onBoot: val('onboot') === '1', agent: /^(1|enabled=1)/.test(val('agent') ?? ''), display: vga.o.type ?? (vga.first || 'std'), osType: val('ostype') ?? 'other', bios: val('bios') ?? 'seabios', machine: val('machine')?.includes('q35') ? 'q35' : 'pc' };
    const keep = (v, list) => list.some(o => (Array.isArray(o) ? o[0] : o) === v) ? list : [v, ...list];
    act({
      title: _('Opties wijzigen'), fields: [{ name: 'name', label: _('Naam'), value: now.name, required: true }, { name: 'description', label: _('Notitie'), type: 'textarea', value: now.description },
        { name: 'onBoot', label: _('Start mee met het platform'), type: 'checkbox', value: now.onBoot }, { name: 'agent', label: _('Guest agent gebruiken'), type: 'checkbox', value: now.agent, hint: _('Moet ook in de VM zijn geïnstalleerd.') },
        { name: 'display', label: _('Beeldscherm'), type: 'select', value: now.display, options: keep(now.display, [['std', _('Standaard VGA')], ['virtio', 'VirtIO-GPU'], ['virtio-gl', _('VirtIO-GPU met 3D')], 'qxl', 'vmware', 'cirrus', ['serial0', _('Seriële terminal')]]) },
        { name: 'osType', label: _('Besturingssysteem'), type: 'select', value: now.osType, options: keep(now.osType, [['l26', 'Linux'], ['win11', _('Windows 11 / Server 2022 en 2025')], ['win10', _('Windows 10 / Server 2016 en 2019')], ['win8', 'Windows 8 / Server 2012'], ['other', _('Anders')]]) },
        { name: 'bios', label: 'Firmware', type: 'select', value: now.bios, options: [['seabios', 'BIOS'], ['ovmf', 'UEFI']], hint: _('Een bestaande installatie start meestal niet meer op als je dit wijzigt.') },
        { name: 'machine', label: _('Machinetype'), type: 'select', value: now.machine, options: [['q35', 'q35 (modern)'], ['pc', 'i440fx']] }],
      submit: ({ digest, ...v }) => { const c = Object.fromEntries(Object.entries(v).filter(([k, x]) => x !== now[k])); if (!Object.keys(c).length) throw new Error(_('Er is niets gewijzigd.')); return api('PUT', url + '/options', { ...c, digest }); }
    });
  }
  await load();
}
