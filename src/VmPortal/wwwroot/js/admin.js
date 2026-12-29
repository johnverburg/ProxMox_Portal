import { h, api, toast, gb, when, status, form, follow } from './lib.js';
import { _, srv, logTerms } from './i18n.js';

const OS = [['l26', 'Linux'], ['win11', _('Windows 11 / Server 2022 en 2025')], ['win10', _('Windows 10 / Server 2016 en 2019')], ['other', _('Anders')]];

export async function createVm(done) {
  let c; try { c = await api('GET', '/admin/create-choices'); } catch (e) { return toast(e.message, 'failed'); }
  const t = await form({
    title: _('VM aanmaken'), ok: _('Aanmaken'), intro: _('De portal kiest zelf de host met de meeste ruimte.'), fields: [
      { name: 'name', label: _('Naam'), required: true, hint: _('Letters, cijfers, streepjes en punten') }, { name: 'vmid', label: _('VM-nummer'), type: 'number', min: 100, hint: _('Leeg = eerste vrije nummer') },
      { name: 'osType', label: _('Besturingssysteem'), type: 'select', options: OS }, { name: 'iso', label: _('Installatie-ISO'), type: 'select', options: [['', _('Geen')], ...c.isos.map(i => [i.id, i.text])] },
      { name: 'cores', label: 'Cores', type: 'number', min: 1, value: 2, required: true }, { name: 'gb', label: _('Geheugen (GB)'), type: 'number', min: 0.5, step: 0.5, value: 4, required: true },
      { name: 'diskGb', label: _('Schijf (GB)'), type: 'number', min: 1, value: 64, required: true }, { name: 'storage', label: _('Opslag'), type: 'select', options: c.storages.map(s => [s.id, _('{0} – {1} vrij', s.id, gb(s.free))]) },
      { name: 'bridge', label: _('Netwerk'), type: 'select', options: c.bridges }, { name: 'vlan', label: 'VLAN', type: 'number', min: 1, max: 4094, hint: _('Leeg = geen VLAN') },
      { name: 'uefi', label: 'UEFI', type: 'checkbox', value: true }, { name: 'tpm', label: 'TPM 2.0', type: 'checkbox', hint: _('Nodig voor Windows 11') }, { name: 'start', label: _('Direct starten'), type: 'checkbox' }],
    submit: ({ gb: g, ...v }) => api('POST', '/vms', { sockets: 1, memoryMb: Math.round(g * 1024), ...v })
  });
  if (t) follow(t, done);
}

export async function cloneVm(vm) {
  let c; try { c = await api('GET', `/vms/${vm.vmid}/hardware/choices`); } catch (e) { return toast(e.message, 'failed'); }
  const t = await form({
    title: _('{0} klonen', vm.name), ok: _('Klonen'), fields: [{ name: 'name', label: _('Naam van de kloon'), required: true, value: vm.name + _('-kloon') }, { name: 'vmid', label: _('VM-nummer'), type: 'number', min: 100, hint: _('Leeg = eerste vrije nummer') },
      { name: 'storage', label: _('Opslag'), type: 'select', options: [['', _('Zelfde als origineel')], ...c.storages.map(s => [s.id, s.id])] }, vm.template && { name: 'linked', label: _('Gekoppelde kloon'), type: 'checkbox', hint: _('Sneller en kleiner, maar blijft afhankelijk van het sjabloon.') }].filter(Boolean),
    submit: v => api('POST', `/vms/${vm.vmid}/clone`, { linked: false, ...v })
  });
  if (t) follow(t);
}

export async function deleteVm(vm) {
  const t = await form({
    title: _('{0} verwijderen', vm.name), danger: true, ok: _('VM definitief verwijderen'), intro: _('De VM, alle schijven en alle snapshots worden gewist. Dit kan niet ongedaan worden gemaakt.'),
    fields: [{ name: 'name', label: _('Typ {0} om te bevestigen', vm.name), required: true }], submit: v => api('POST', `/vms/${vm.vmid}/delete`, v)
  });
  if (t) { location.hash = '#/'; follow(t); }
}

export async function users(main, ok) {
  let data, vms, sel, checked, dirty = false;
  const search = h('input', { type: 'search', placeholder: _('Zoek gebruiker'), 'aria-label': _('Zoek gebruiker'), oninput: left }), vmSearch = h('input', { type: 'search', placeholder: _('Zoek VM'), 'aria-label': _('Zoek VM'), oninput: draw });
  const people = h('ul', { className: 'pick' }), right = h('div', { className: 'card' }), info = h('div');
  async function load(refresh) {
    [data, vms] = await Promise.all([api('GET', '/admin/users' + (refresh ? '?refresh=true' : '')), api('GET', '/vms')]);
    vms = vms.filter(v => !v.template);
    if (!ok()) return;
    info.replaceChildren(...(data.source === 'logins' ? [h('div', { className: 'msg' }, _("Gebruikers verschijnen hier nadat ze één keer hebben ingelogd. Vul de groep-ID's in de configuratie in om groepsleden direct te zien."))] : data.source === 'error' ? [h('div', { className: 'msg bad' }, _('De Entra-groep kan nu niet worden gelezen. Je ziet alleen gebruikers die eerder hebben ingelogd.'))] : []));
    choose(data.users.find(u => u.oid === sel?.oid) ?? null);
  }
  function choose(u) { sel = u; checked = new Set(u?.vmids ?? []); dirty = false; vmSearch.value = ''; left(); draw(); }
  function left() {
    const q = search.value.trim().toLowerCase(), list = data.users.filter(u => `${u.name} ${u.upn}`.toLowerCase().includes(q));
    people.replaceChildren(...(list.length ? list.map(u => h('li', {}, h('button', { 'aria-pressed': String(u.oid === sel?.oid), onclick: () => { if (!dirty || confirm(_('Je hebt niet-opgeslagen vinkjes. Toch wisselen?'))) choose(u); } }, h('strong', {}, u.name),
      h('div', { className: 'muted small wrap' }, u.isAdmin ? _("Beheerder – alle VM's") : u.vmids.length === 1 ? '1 VM' : _("{0} VM's", u.vmids.length), u.inGroup ? '' : _(' – niet meer in de groep'))))) : [h('li', { className: 'empty' }, _('Geen gebruikers'))]));
  }
  function draw() {
    if (!sel) return right.replaceChildren(h('div', { className: 'empty' }, h('strong', {}, _('Kies een gebruiker')), _("Daarna vink je aan op welke VM's deze persoon volledige rechten heeft.")));
    if (sel.isAdmin) return right.replaceChildren(h('div', { className: 'empty' }, h('strong', {}, sel.name), _("Beheerders hebben altijd rechten op alle VM's.")));
    const q = vmSearch.value.trim().toLowerCase(), shown = vms.filter(v => `${v.name} ${v.vmid} ${v.tags.join(' ')}`.toLowerCase().includes(q));
    const count = h('span', { className: 'muted' }), save = h('button', { className: 'btn primary', onclick: store }, _('Opslaan'));
    const update = () => { dirty = checked.size !== sel.vmids.length || sel.vmids.some(v => !checked.has(v)); count.textContent = `${_('{0} van {1} aangevinkt', checked.size, vms.length)}${dirty ? _(' – nog niet opgeslagen') : ''}`; save.disabled = !dirty; onbeforeunload = dirty ? e => e.preventDefault() : null; };
    const all = on => { shown.forEach(v => on ? checked.add(v.vmid) : checked.delete(v.vmid)); draw(); };
    const at = right.querySelector('.vms')?.scrollTop ?? 0;
    const box = h('div', { className: 'vms' }, shown.length ? shown.map(v => h('label', { className: 'check' }, h('input', { type: 'checkbox', checked: checked.has(v.vmid), onchange: e => { e.target.checked ? checked.add(v.vmid) : checked.delete(v.vmid); update(); } }), h('span', {}, v.name), h('span', { className: 'muted small' }, v.vmid), status(v.status))) : h('div', { className: 'empty' }, _("Geen VM's gevonden")));
    const typing = document.activeElement === vmSearch;
    right.replaceChildren(h('div', { className: 'ch' }, h('div', {}, h('h2', {}, sel.name), h('div', { className: 'muted small' }, sel.upn, sel.lastLogin ? _(' – laatst ingelogd {0}', when(sel.lastLogin)) : _(' – nog niet ingelogd'))), h('span', { className: 'spacer' }), vmSearch,
      h('button', { className: 'btn mini', onclick: () => all(true) }, q ? _('Gevonden aanvinken') : _('Alles aanvinken')), h('button', { className: 'btn mini', onclick: () => all(false) }, _('Uitvinken'))), box, h('div', { className: 'foot' }, count, save));
    box.scrollTop = at; update();
    if (typing) vmSearch.focus();
  }
  async function store() {
    try { await api('PUT', `/admin/users/${encodeURIComponent(sel.oid)}/vms`, { vmids: [...checked], version: sel.version }); toast(_('Rechten van {0} opgeslagen', sel.name), 'ok'); await load(); }
    catch (e) { toast(e.message, 'failed'); }
  }
  main.replaceChildren(h('div', { className: 'head' }, h('div', {}, h('h1', {}, _('Gebruikers en rechten')), h('div', { className: 'muted' }, _('Wie mag inloggen bepaal je in Entra. Hier bepaal je wat iemand ziet.'))), h('button', { className: 'btn', onclick: () => load(true).catch(e => toast(e.message, 'failed')) }, _('Vernieuwen'))), info,
    h('div', { className: 'split' }, h('div', { className: 'card' }, h('div', { className: 'ch' }, search), people), right));
  await load();
}

export async function limits(main, ok) {
  const l = await api('GET', '/admin/limits');
  if (!ok()) return;
  const f = (name, label, value, step) => h('label', {}, label, h('input', { name, type: 'number', min: step ?? 1, step: step ?? 1, value: value ?? '', placeholder: _('Onbeperkt') }));
  const n = x => x === '' ? null : Number(x);
  main.replaceChildren(h('div', { className: 'head' }, h('div', {}, h('h1', {}, _('Limieten')), h('div', { className: 'muted' }, _("Maximum per VM voor gebruikers. Leeg = onbeperkt. Beheerders hebben geen limiet, en bestaande VM's blijven zoals ze zijn.")))),
    h('div', { className: 'card narrow' }, h('form', { className: 'note', onsubmit: async e => {
      e.preventDefault(); const d = e.target.elements;
      try { await api('PUT', '/admin/limits', { maxCores: n(d.cores.value), maxMemoryMb: d.mem.value === '' ? null : Math.round(Number(d.mem.value) * 1024), maxDiskGb: n(d.disk.value) }); toast(_('Limieten opgeslagen'), 'ok'); } catch (x) { toast(x.message, 'failed'); }
    } }, f('cores', _('CPU-cores'), l.maxCores), f('mem', _('Geheugen (GB)'), l.maxMemoryMb && l.maxMemoryMb / 1024, 0.5), f('disk', _('Totale schijfruimte (GB)'), l.maxDiskGb), h('div', { className: 'actions' }, h('button', { className: 'btn primary' }, _('Opslaan'))))));
}

export async function audit(main, ok) {
  const card = h('div', { className: 'tablewrap' }); let wait, latest = 0;
  const search = h('input', { type: 'search', placeholder: _('Zoek op persoon, VM of actie'), 'aria-label': _('Zoeken'), oninput: () => { clearTimeout(wait); wait = setTimeout(refresh, 300); } });
  const again = h('button', { className: 'btn', type: 'button', onclick: () => { clearTimeout(wait); refresh(); } }, _('Vernieuwen'));
  async function load() {
    const mine = ++latest; // a slower, older answer must not replace a newer one
    const rows = await api('GET', '/admin/audit?search=' + encodeURIComponent(search.value) + logTerms(search.value).map(t => '&also=' + encodeURIComponent(t)).join(''));
    if (!ok() || mine !== latest) return;
    card.replaceChildren(rows.length ? h('table', {}, h('thead', {}, h('tr', {}, [_('Tijd'), _('Wie'), _('Actie'), 'VM', 'Details', _('Resultaat')].map(t => h('th', {}, t)))), h('tbody', {}, rows.map(r => h('tr', {}, h('td', { className: 'num small nw' }, when(r.time)), h('td', { title: r.upn }, r.user), h('td', {}, srv(r.action)), h('td', {}, r.vm ? `${r.vm} (${r.vmid})` : ''), h('td', { className: 'wrap small' }, srv(r.detail)), h('td', { className: 'wrap small' }, srv(r.result)))))) : h('div', { className: 'empty' }, _('Niets gevonden')));
  }
  async function refresh() {
    again.disabled = true;
    try { await load(); } catch (e) { if (ok()) toast(e.message, 'failed'); }
    again.disabled = false;
  }
  main.replaceChildren(h('div', { className: 'tablebar' }, h('div', {}, h('h1', {}, _('Logboek')), h('div', { className: 'muted' }, _('De laatste 300 regels die aan je zoekopdracht voldoen'))), search, again), card);
  await load();
}
