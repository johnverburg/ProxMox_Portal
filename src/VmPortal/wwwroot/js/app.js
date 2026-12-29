import { h, api, toast, gb, uptime, when, status, form, follow } from './lib.js';
import { hardware } from './hardware.js';
import { certificates } from './certificates.js';
import { updates } from './update.js';
import { users, limits, audit, cloneVm, deleteVm } from './admin.js';
import { createVm } from './wizard.js';
import { _, page } from './i18n.js';

page();
const main = document.getElementById('main');
export let me;
let timer, turn = 0;

/** Draws a page and repeats refresh(); stops as soon as another page opens. */
function poll(ms, fn) {
  const mine = turn;
  const run = async () => {
    if (mine !== turn) return;
    if (!document.hidden) try { await fn(); } catch (e) { if (e.status === 404) return location.assign('#/'); }
    if (mine === turn) timer = setTimeout(run, ms);
  };
  timer = setTimeout(run, ms);
}
const alive = mine => mine === turn;

export async function power(vm, action, after) {
  const ask = {
    stop: [_('Geforceerd stoppen'), _('De VM gaat direct uit, alsof je de stekker eruit trekt. Niet-opgeslagen werk gaat verloren.')],
    reset: [_('Harde reset'), _('De VM start direct opnieuw op zonder af te sluiten. Niet-opgeslagen werk gaat verloren.')],
    shutdown: [_('Afsluiten'), _('Het besturingssysteem sluit netjes af.')], reboot: [_('Herstarten'), _('Het besturingssysteem start netjes opnieuw op.')],
  }[action];
  const send = () => api('POST', `/vms/${vm.vmid}/power`, { action });
  try {
    const t = ask ? await form({ title: `${ask[0]}: ${vm.name}`, intro: ask[1], ok: ask[0], danger: action === 'stop' || action === 'reset', submit: send }) : await send();
    if (t) { after?.(); follow(t, after); }
  } catch (e) { toast(e.message, 'failed'); }
}
export const openConsole = vm => window.open(`/console.html?vm=${vm.vmid}`, `vm${vm.vmid}`, 'width=1100,height=800');

async function list(mine) {
  let vms = await api('GET', '/vms');
  if (!alive(mine)) return;
  const search = h('input', { type: 'search', placeholder: _('Zoek op naam, nummer of tag'), 'aria-label': _('Zoeken'), oninput: draw });
  const filter = h('select', { 'aria-label': 'Status', onchange: draw }, h('option', { value: '' }, _('Alle statussen')), h('option', { value: 'running' }, _('Aan')), h('option', { value: 'stopped' }, _('Uit')));
  const body = h('div', { className: 'tablewrap' }), count = document.getElementById('count');
  main.replaceChildren(h('div', { className: 'tablebar' }, h('h1', {}, me.isAdmin ? _("Alle VM's") : _("Mijn VM's")),
    h('div', { className: 'bar' }, search, filter, me.canCreate && h('button', { className: 'btn primary', onclick: () => createVm(reload) }, _('VM aanmaken')))), body);
  async function reload() { vms = await api('GET', '/vms'); if (alive(mine)) draw(); }
  function draw() {
    const q = search.value.trim().toLowerCase();
    const rows = vms.filter(v => (!filter.value || v.status === filter.value) && (!q || `${v.name} ${v.vmid} ${v.tags.join(' ')}`.toLowerCase().includes(q)));
    count.textContent = _('{0} van {1} aan', vms.filter(v => v.status === 'running').length, vms.length);
    if (!rows.length) return body.replaceChildren(h('div', { className: 'empty' }, vms.length ? h('strong', {}, _("Geen VM's gevonden")) : h('strong', {}, _("Er zijn nog geen VM's aan je toegewezen")), vms.length ? _('Pas je zoekopdracht aan.') : _('Een beheerder kan je rechten geven.')));
    body.replaceChildren(h('table', {}, h('thead', {}, h('tr', {}, h('th', {}, _('Naam')), h('th', {}, 'Status'), h('th', { className: 'hide-s' }, 'CPU'), h('th', { className: 'hide-s' }, _('Geheugen')), h('th', { className: 'hide-s' }, _('Aan sinds')), h('th', {}))),
      h('tbody', {}, rows.map(v => h('tr', { className: 'go', onclick: e => { if (!e.target.closest('button,a')) location.hash = `#/vm/${v.vmid}`; } },
        h('td', {}, h('a', { className: 'name', href: `#/vm/${v.vmid}` }, v.name), ' ', h('span', { className: 'muted small' }, v.vmid), ' ', v.template && h('span', { className: 'tag' }, _('sjabloon')), v.tags.map(t => [' ', h('span', { className: 'tag' }, t)])),
        h('td', {}, v.busy || v.lock ? h('span', { className: 'muted' }, _('Bezig…')) : status(v.status)),
        h('td', { className: 'hide-s num' }, meter(v.status === 'running' ? v.cpu : 0, v.status === 'running' ? _('{0}% van {1}', Math.round(v.cpu * 100), v.cores) : `${v.cores} cores`)),
        h('td', { className: 'hide-s num' }, meter(v.status === 'running' && v.maxMem ? v.mem / v.maxMem : 0, v.status === 'running' ? _('{0} van {1}', gb(v.mem), gb(v.maxMem)) : gb(v.maxMem))),
        h('td', { className: 'hide-s num' }, uptime(v.uptime)),
        h('td', { className: 'acts' }, v.template ? null : v.status === 'running' ? h('button', { className: 'btn mini', onclick: () => openConsole(v) }, 'Console') : h('button', { className: 'btn mini', disabled: v.busy, onclick: () => power(v, 'start', reload) }, _('Starten'))))))));
  }
  draw();
  poll(5000, reload);
}
function meter(part, text) {
  const bar = h('i'); bar.style.width = Math.min(100, Math.round(part * 100)) + '%';
  return [text, h('div', { className: 'meter' }, bar)];
}

async function detail(mine, id, tab = 'overzicht') {
  let vm = await api('GET', `/vms/${id}`);
  if (!alive(mine)) return;
  const top = h('div', { className: 'head' }), body = h('div');
  const tabs = [['overzicht', _('Overzicht')], ['hardware', 'Hardware'], ['snapshots', 'Snapshots']];
  main.replaceChildren(top, h('nav', { className: 'tabs', 'aria-label': _('Onderdelen van deze VM') }, tabs.map(([k, t]) => h('a', { href: `#/vm/${id}/${k}`, 'aria-current': k === tab ? 'page' : null }, t))), body);
  async function reload() { vm = await api('GET', `/vms/${id}`); if (alive(mine)) draw(); }
  function draw() {
    const on = vm.status === 'running', busy = vm.busy, p = a => () => power(vm, a, reload);
    const b = (t, a, off, cls = '') => h('button', { className: 'btn ' + cls, disabled: busy || off, onclick: p(a) }, t);
    top.replaceChildren(h('div', {}, h('h1', {}, vm.name), h('div', { className: 'muted' }, `VM ${vm.vmid}`, h('span', { className: 'gap' }), busy || vm.lock ? _('Bezig…') : status(vm.status))),
      h('div', { className: 'bar' }, vm.template ? null : [
        on ? h('button', { className: 'btn primary', onclick: () => openConsole(vm) }, 'Console') : vm.status === 'paused' ? b(_('Hervatten'), 'resume', false, 'primary') : b(_('Starten'), 'start', false, 'primary'),
        b(_('Herstarten'), 'reboot', !on), b(_('Afsluiten'), 'shutdown', !on),
        h('select', { 'aria-label': _('Meer acties'), disabled: busy, onchange: e => { const a = e.target.value; e.target.value = ''; if (a) power(vm, a, reload); } },
          h('option', { value: '' }, _('Meer…')), h('option', { value: 'stop', disabled: vm.status === 'stopped' }, _('Geforceerd stoppen')), h('option', { value: 'reset', disabled: !on }, _('Harde reset')), h('option', { value: 'pause', disabled: !on }, _('Pauzeren')))],
        me.isAdmin && h('button', { className: 'btn', onclick: () => cloneVm(vm) }, _('Klonen')),
        me.isAdmin && h('button', { className: 'btn danger', disabled: busy || vm.status !== 'stopped', title: vm.status !== 'stopped' ? _('Zet de VM eerst uit') : null, onclick: () => deleteVm(vm) }, _('Verwijderen'))));
    if (tab === 'overzicht') overview();
  }
  let note;
  function overview() {
    const on = vm.status === 'running', fact = (t, d) => h('div', {}, h('dt', {}, t), h('dd', { className: 'num' }, d));
    body.replaceChildren(h('div', { className: 'card' }, h('dl', { className: 'facts' },
      fact('CPU', on ? meter(vm.cpu, _('{0}% van {1} cores', Math.round(vm.cpu * 100), vm.cores)) : `${vm.cores} cores`),
      fact(_('Geheugen'), on ? meter(vm.mem / vm.maxMem, _('{0} van {1}', gb(vm.mem), gb(vm.maxMem))) : gb(vm.maxMem)),
      fact(_('Opstartschijf'), gb(vm.disk)), fact(_('Aan sinds'), uptime(vm.uptime)))), note ?? '');
  }
  draw();
  if (tab === 'hardware') hardware(body, id, () => alive(mine), reload);
  else if (tab === 'snapshots') snapshots(body, id, () => alive(mine), () => vm, reload);
  else api('GET', `/vms/${id}/hardware`).then(hw => { const d = hw.items.find(i => i.key === 'description')?.value; if (d) { note = h('div', { className: 'card' }, h('div', { className: 'ch' }, h('h2', {}, _('Notitie'))), h('div', { className: 'note' }, d)); overview(); } }).catch(() => {});
  poll(4000, reload);
}

async function snapshots(body, id, ok, vm, changed) {
  const url = `/vms/${id}/snapshots`;
  async function load() {
    let all;
    try { all = await api('GET', url); } catch (e) { return body.replaceChildren(h('div', { className: 'msg bad' }, e.message)); }
    if (!ok()) return;
    const snaps = all.filter(s => !s.current).sort((a, b) => b.time - a.time), parent = all.find(s => s.current)?.parent;
    const act = async (o) => { const t = await form(o); if (t) follow(t, () => { if (ok()) { load(); changed(); } }); };
    body.replaceChildren(h('div', { className: 'card' }, h('div', { className: 'ch' }, h('h2', {}, 'Snapshots'), h('button', {
      className: 'btn primary', onclick: () => act({
        title: _('Snapshot maken'), ok: _('Maken'), fields: [{ name: 'name', label: _('Naam'), value: 'snap-' + new Date().toLocaleString('sv').slice(0, 16).replace(/[-:]/g, '').replace(' ', '-'), required: true, hint: _('Letters, cijfers, - en _') }, { name: 'description', label: _('Omschrijving'), type: 'textarea' },
          vm().status === 'running' && { name: 'includeMemory', label: _('Ook het werkgeheugen opslaan'), type: 'checkbox', hint: _('De VM gaat bij terugzetten verder waar hij was. Duurt langer.') }].filter(Boolean),
        submit: v => api('POST', url, { includeMemory: false, ...v })
      })
    }, _('Snapshot maken'))),
      snaps.length ? h('table', {}, h('thead', {}, h('tr', {}, h('th', {}, _('Naam')), h('th', {}, _('Gemaakt')), h('th', { className: 'hide-s' }, _('Omschrijving')), h('th', {}))), h('tbody', {}, snaps.map(s => h('tr', {},
        h('td', {}, h('strong', {}, s.name), ' ', s.memory && h('span', { className: 'tag' }, _('met geheugen')), ' ', s.name === parent && h('span', { className: 'tag' }, _('huidige basis'))),
        h('td', { className: 'num' }, when(s.time * 1000)), h('td', { className: 'hide-s wrap' }, s.description),
        h('td', { className: 'acts' },
          h('button', { className: 'btn mini', onclick: () => act({ title: _('Terugzetten naar {0}', s.name), intro: _('Alles wat na dit snapshot is gewijzigd, gaat verloren.'), ok: _('Terugzetten'), danger: true, submit: () => api('POST', `${url}/${s.name}/rollback`) }) }, _('Terugzetten')),
          h('button', { className: 'btn mini', onclick: () => act({ title: `Snapshot ${s.name}`, fields: [{ name: 'description', label: _('Omschrijving'), type: 'textarea', value: s.description }], submit: v => api('PUT', `${url}/${s.name}`, v) }) }, _('Bewerken')),
          h('button', { className: 'btn mini danger', onclick: () => act({ title: _('Snapshot {0} verwijderen', s.name), intro: _('Je kunt daarna niet meer terug naar dit moment. De VM zelf verandert niet.'), ok: _('Verwijderen'), danger: true, submit: () => api('DELETE', `${url}/${s.name}`) }) }, _('Verwijderen')))))))
        : h('div', { className: 'empty' }, h('strong', {}, _('Nog geen snapshots')), _('Maak er een voordat je iets spannends doet.'))));
  }
  body.replaceChildren(h('p', { className: 'muted' }, _('Laden…')));
  await load();
}

const adminPages = { gebruikers: [_('Gebruikers'), users], limieten: [_('Limieten'), limits], logboek: [_('Logboek'), audit] };
async function route() {
  clearTimeout(timer);
  onbeforeunload = null;
  document.getElementById('count').textContent = '';
  const mine = ++turn, [page, id, tab] = location.hash.replace(/^#\/?/, '').split('/');
  document.getElementById('nav').replaceChildren(...[['', _("VM's")], ...(me.isAdmin ? Object.entries(adminPages).map(([k, v]) => [k, v[0]]) : [])]
    .map(([k, t]) => h('a', { href: '#/' + k, 'aria-current': (k === page || (k === '' && page === 'vm')) ? 'page' : null }, t)));
  try {
    if (page === 'vm' && /^\d+$/.test(id)) await detail(mine, id, tab);
    else if (me.isAdmin && adminPages[page]) await adminPages[page][1](main, () => alive(mine));
    else await list(mine);
  } catch (e) {
    if (alive(mine)) main.replaceChildren(h('div', { className: 'msg bad' }, e.message), h('button', { className: 'btn', onclick: route }, _('Opnieuw proberen')));
  }
}
me = await api('GET', '/me').catch(e => { main.replaceChildren(h('div', { className: 'msg bad' }, e.message)); });
if (me) {
  document.getElementById('me').textContent = me.name + (me.isAdmin ? _(' (beheerder)') : '');
  if (me.isAdmin) { updates(document.getElementById('upd')); certificates(document.getElementById('certs')); }
  addEventListener('hashchange', () => { route(); main.focus(); main.scrollTo(0, 0); });
  route();
}
