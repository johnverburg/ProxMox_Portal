import { h, api, toast, gb, when, status, form, follow } from './lib.js';
import { _, srv, logTerms } from './i18n.js';

export async function cloneVm(vm) {
  let c; try { c = await api('GET', `/vms/${vm.vmid}/hardware/choices`); } catch (e) { return toast(e.message, 'failed'); }
  const t = await form({
    title: _('{0} klonen', vm.name), ok: _('Klonen'), fields: [{ name: 'name', label: _('Naam van de kloon'), required: true, value: vm.name + _('-kloon') },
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
  const may = h('div', { className: 'may' });
  const people = h('ul', { className: 'pick' }), right = h('div', { className: 'card' }), info = h('div');
  async function load(refresh) {
    [data, vms] = await Promise.all([api('GET', '/admin/users' + (refresh ? '?refresh=true' : '')), api('GET', '/vms')]);
    vms = vms.filter(v => !v.template);
    if (!ok()) return;
    info.replaceChildren(...(data.source === 'logins' ? [h('div', { className: 'msg' }, _("Gebruikers verschijnen hier nadat ze één keer hebben ingelogd. Vul de groep-ID's in de configuratie in om groepsleden direct te zien."))] : data.source === 'error' ? [h('div', { className: 'msg bad' }, _('De Entra-groep kan nu niet worden gelezen. Je ziet alleen gebruikers die eerder hebben ingelogd.'))] : []));
    choose(data.users.find(u => u.oid === sel?.oid) ?? null);
  }
  function choose(u) { sel = u; checked = new Set(u?.vmids ?? []); dirty = false; vmSearch.value = ''; left(); rights(); draw(); }
  /** Works right away, separate from the ticks below it. */
  function rights() {
    if (!sel || sel.isAdmin) return may.replaceChildren();
    const url = `/admin/users/${encodeURIComponent(sel.oid)}/`, u = sel;
    const run = async (call, text) => {
      try { await call(); toast(text, 'ok'); } catch (e) { toast(e.message, 'failed'); }
      try { const fresh = (await api('GET', '/admin/users')).users.find(x => x.oid === u.oid); if (fresh) Object.assign(u, { canCreate: fresh.canCreate, created: fresh.created }); } catch { /* the next load shows it */ }
      if (ok()) { left(); rights(); }
    };
    may.replaceChildren(h('label', { className: 'check' }, h('input', { type: 'checkbox', role: 'switch', checked: u.canCreate, onchange: e => { const allowed = e.target.checked; run(() => api('PUT', url + 'create', { allowed }), allowed ? _("{0} mag nu VM's aanmaken", u.name) : _("{0} mag geen VM's meer aanmaken", u.name)); } }),
      h('span', {}, _("Mag VM's aanmaken"), h('small', {}, data.maxNew ? _('Deze maand: {0} van {1}', u.created, data.maxNew) : _('Deze maand: {0}', u.created)))),
      h('button', { className: 'btn mini', disabled: !u.created, onclick: () => run(() => api('POST', url + 'create-reset'), _('Teller van {0} staat op 0', u.name)) }, _('Teller resetten')));
  }
  function left() {
    const q = search.value.trim().toLowerCase(), list = data.users.filter(u => `${u.name} ${u.upn}`.toLowerCase().includes(q));
    people.replaceChildren(...(list.length ? list.map(u => h('li', {}, h('button', { 'aria-pressed': String(u.oid === sel?.oid), onclick: () => { if (!dirty || confirm(_('Je hebt niet-opgeslagen vinkjes. Toch wisselen?'))) choose(u); } }, h('strong', {}, u.name),
      h('div', { className: 'muted small wrap' }, u.isAdmin ? _("Beheerder – alle VM's") : u.vmids.length === 1 ? '1 VM' : _("{0} VM's", u.vmids.length), !u.isAdmin && u.canCreate && _(' – mag aanmaken'), u.inGroup ? '' : _(' – niet meer in de groep'))))) : [h('li', { className: 'empty' }, _('Geen gebruikers'))]));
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
      h('button', { className: 'btn mini', onclick: () => all(true) }, q ? _('Gevonden aanvinken') : _('Alles aanvinken')), h('button', { className: 'btn mini', onclick: () => all(false) }, _('Uitvinken'))), may, box, h('div', { className: 'foot' }, count, save));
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
  const [l, p] = await Promise.all([api('GET', '/admin/limits'), api('GET', '/admin/policy').catch(e => ({ error: e.message }))]);
  if (!ok()) return;
  const f = (name, label, value, step) => h('label', {}, label, h('input', { name, type: 'number', min: step ?? 1, step: step ?? 1, value: value ?? '', placeholder: _('Onbeperkt') }));
  const n = x => x === '' ? null : Number(x);
  const card = (title, intro, submit, ...fields) => h('div', { className: 'card' }, h('div', { className: 'ch' }, h('h2', {}, title)), h('form', { className: 'note', onsubmit: async e => {
    e.preventDefault(); const b = e.target.querySelector('.actions .btn'); b.disabled = true;
    try { await submit(e.target.elements); } catch (x) { toast(x.message, 'failed'); }
    b.disabled = false;
  } }, h('p', { className: 'muted small' }, intro), fields, h('div', { className: 'actions' }, h('button', { className: 'btn primary' }, _('Opslaan')))));
  const pick = (name, label, list, value) => h('label', {}, label, h('select', { name, required: true }, h('option', { value: '', selected: !value }, _('Kies…')), [...new Set([...list, ...(value ? [value] : [])])].map(o => h('option', { value: o, selected: o === value }, o))));
  const right = (good, yes, no, command) => h('div', { className: 'right' }, h('strong', { className: good ? 'yes' : 'no' }, good ? '✓ ' + yes : '✗ ' + no), !good && h('pre', { tabIndex: 0 }, command));

  const vlanRow = (id = '', name = '') => {
    const row = h('div', { className: 'vlan' }, h('input', { type: 'number', min: 1, max: 4094, step: 1, value: id, placeholder: 'ID', 'aria-label': 'VLAN ID' }), h('input', { value: name, maxLength: 40, autocomplete: 'off', placeholder: _('Naam, bijvoorbeeld Servers'), 'aria-label': _('Naam van het VLAN') }),
      h('button', { type: 'button', className: 'btn mini', 'aria-label': _('VLAN verwijderen'), title: _('VLAN verwijderen'), onclick: () => { row.remove(); if (!vlanRows.children.length) vlanRows.append(vlanRow()); } }, '✕'));
    return row;
  };
  const vlanRows = h('div'), known = p.policy?.vlans ?? [];
  vlanRows.append(...(known.length ? known.map(id => vlanRow(id, p.policy.vlanNames?.[id])) : [vlanRow()]));

  main.replaceChildren(h('div', { className: 'head' }, h('div', {}, h('h1', {}, _('Limieten')), h('div', { className: 'muted' }, _("Regels voor gebruikers en voor nieuwe VM's. Bestaande VM's blijven zoals ze zijn.")))),
    h('div', { className: 'cards' },
      card(_('Limieten voor gebruikers'), _('Leeg = onbeperkt. Beheerders hebben geen limiet.'), async d => {
        await api('PUT', '/admin/limits', { maxCores: n(d.cores.value), maxMemoryMb: d.mem.value === '' ? null : Math.round(Number(d.mem.value) * 1024), maxDiskGb: n(d.disk.value), maxNewPerMonth: n(d.month.value) });
        toast(_('Limieten opgeslagen'), 'ok');
      }, f('cores', _('CPU-cores per VM'), l.maxCores), f('mem', _('Geheugen per VM (GB)'), l.maxMemoryMb && l.maxMemoryMb / 1024, 0.5), f('disk', _('Totale schijfruimte per VM (GB)'), l.maxDiskGb), f('month', _("Nieuwe VM's per gebruiker per maand"), l.maxNewPerMonth)),
      p.error ? h('div', { className: 'msg bad' }, p.error) : card(_("Vaste waarden voor nieuwe VM's"), _('Deze waarden kan niemand wijzigen in de wizard. Voor gebruikers gelden ze ook op het tabblad Hardware.'), async d => {
        const rows = [...vlanRows.children].map(r => [...r.querySelectorAll('input')].map(i => i.value.trim())).filter(([id, name]) => id || name), vlans = rows.map(([id]) => Number(id));
        if (new Set(vlans).size !== vlans.length) throw new Error(_('Een VLAN staat er dubbel in.'));
        await api('PUT', '/admin/policy', { isoStorage: d.iso.value, diskStorage: d.disk.value, bridge: d.bridge.value, vlans, vlanNames: Object.fromEntries(rows.filter(([id]) => id)) });
        toast(_('Vaste waarden opgeslagen'), 'ok');
      }, pick('iso', _('Opslag met ISO-bestanden'), p.isoStorages, p.policy.isoStorage), pick('disk', _('Opslag voor schijven'), p.storages, p.policy.diskStorage), pick('bridge', _('Netwerk'), p.bridges, p.policy.bridge),
        h('fieldset', {}, h('legend', {}, _("Toegestane VLAN's")), vlanRows, h('button', { type: 'button', className: 'btn mini', onclick: () => { vlanRows.append(vlanRow()); vlanRows.lastChild.querySelector('input').focus(); } }, _('VLAN toevoegen')))),
      !p.error && h('div', { className: 'card' }, h('div', { className: 'ch' }, h('h2', {}, _('Rechten van de portal in Proxmox'))), h('div', { className: 'note plain' },
        right(p.ha, _("VM's toevoegen aan High Availability"), _("VM's toevoegen aan High Availability: recht ontbreekt. VM's aanmaken werkt nog niet."), 'pveum role add VmPortalHA --privs "Sys.Console"\npveum acl modify / --users svc-portal@pve \\\n  --roles VmPortalHA --propagate 0'),
        right(p.load, _('De belasting van de hosts zien'), _('De belasting van de hosts zien: recht ontbreekt. De portal telt nu alleen het uitgedeelde geheugen.'), 'pveum role add VmPortalNodes --privs "Sys.Audit"\npveum acl modify /nodes --users svc-portal@pve \\\n  --roles VmPortalNodes'),
        !(p.ha && p.load) && h('p', { className: 'muted small' }, _('Voer de opdrachten als root uit op één Proxmox-host en vernieuw daarna deze pagina.'))))));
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
