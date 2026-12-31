import { _, srv, locale } from './i18n.js';
// Everything from the server is placed with textContent, never as HTML.
export function h(tag, props = {}, ...kids) {
  const e = document.createElement(tag);
  for (const [k, v] of Object.entries(props ?? {})) {
    if (v === undefined || v === null || v === false) continue;
    if (k.startsWith('on')) e.addEventListener(k.slice(2), v);
    else if (k in e && k !== 'list' && k !== 'form') e[k] = v;
    else e.setAttribute(k, v === true ? '' : v);
  }
  e.append(...kids.flat(9).filter(k => k !== null && k !== undefined && k !== false));
  return e;
}

export async function api(method, path, body) {
  let r;
  try {
    // Without a time limit one lost answer (VPN, sleep) would stop the refreshing of a page for good.
    const signal = method === 'GET' ? AbortSignal.timeout(/^\/(vms|tasks)/.test(path) ? 20000 : 90000) : undefined;
    r = await fetch('/api' + path, { signal, method, headers: body === undefined ? {} : { 'Content-Type': 'application/json' }, body: body === undefined ? undefined : JSON.stringify(body) });
  } catch { throw new Error(_('De portal is niet bereikbaar. Controleer je verbinding.')); }
  if (r.status === 401) { location.assign('/'); return new Promise(() => {}); }
  let text;
  try { text = await r.text(); } catch { throw new Error(_('De portal is niet bereikbaar. Controleer je verbinding.')); }
  let data = null;
  try { data = text ? JSON.parse(text) : null; } catch { /* geen JSON */ }
  if (!r.ok) throw Object.assign(new Error(srv(data?.error) ?? (r.status === 403 ? _('Je hebt hier geen rechten voor.') : _('Er ging iets mis in de portal.'))), { status: r.status });
  const fresh = document.getElementById('fresh');
  if (fresh && method === 'GET') fresh.textContent = _('Bijgewerkt om {0}', new Date().toLocaleTimeString(locale));
  return data;
}

export function toast(text, kind = '') {
  const t = h('div', { className: 'toast ' + kind }, text);
  document.getElementById('toasts').append(t);
  setTimeout(() => t.remove(), kind === 'failed' ? 12000 : 5000);
  return t;
}

export function gb(bytes) {
  const g = bytes / 1073741824;
  return g >= 1024 ? (g / 1024).toLocaleString(locale, { maximumFractionDigits: 1 }) + ' TB' : g.toLocaleString(locale, { maximumFractionDigits: g < 10 ? 1 : 0 }) + ' GB';
}
export function uptime(s) {
  if (!s) return '–';
  const d = Math.floor(s / 86400), u = Math.floor(s / 3600) % 24, m = Math.floor(s / 60) % 60;
  return d ? _('{0} d {1} u', d, u) : u ? _('{0} u {1} min', u, m) : `${m} min`;
}
/** A VLAN number with the name an administrator gave it. */
export const vlanText = (id, names) => names?.[id] ? `${id} – ${names[id]}` : String(id);
export const when = v => new Date(v).toLocaleString(locale, { dateStyle: 'medium', timeStyle: 'short' });
export const STATUS = { running: _('Aan'), stopped: _('Uit'), paused: _('Gepauzeerd'), unknown: _('Onbekend') };
export const status = s => h('span', { className: 'st ' + s }, STATUS[s] ?? s);

/** Builds a dialog with a form. fields: {name,label,type,value,options,hint,min,max,required}. submit(values) may throw to show an error. */
export function form({ title, intro, fields = [], ok = _('Opslaan'), danger, submit }) {
  return new Promise(resolve => {
    const err = h('p', { className: 'err', role: 'alert', hidden: true });
    const inputs = {};
    const rows = fields.map(f => {
      let i;
      if (f.type === 'select') i = h('select', {}, f.options.map(o => { const [v, t] = Array.isArray(o) ? o : [o, o]; return h('option', { value: v, selected: v === f.value }, t); }));
      else if (f.type === 'textarea') i = h('textarea', { rows: 5, value: f.value ?? '' });
      else if (f.type === 'checkbox') i = h('input', { type: 'checkbox', checked: !!f.value });
      else i = h('input', { type: f.type ?? 'text', value: f.value ?? '', min: f.min, max: f.max, required: f.required, autocomplete: 'off', step: f.step });
      inputs[f.name] = [i, f];
      return f.type === 'checkbox' ? h('label', { className: 'check' }, i, h('span', {}, f.label, f.hint && h('small', {}, f.hint)))
        : h('label', {}, f.label, i, f.hint && h('small', {}, f.hint));
    });
    const go = h('button', { className: 'btn ' + (danger ? 'solid' : 'primary') }, ok);
    const d = h('dialog', { 'aria-label': title }, h('form', {
      onsubmit: async ev => {
        ev.preventDefault();
        const v = {};
        for (const [n, [i, f]] of Object.entries(inputs))
          v[n] = f.type === 'checkbox' ? i.checked : f.type === 'number' || f.number ? (i.value === '' ? null : Number(i.value)) : i.value;
        go.disabled = true; err.hidden = true;
        try { const r = await submit(v); resolve(r ?? true); d.close(); }
        catch (e) { err.textContent = e.message; err.hidden = false; go.disabled = false; }
      }
    }, h('h2', {}, title), intro && h('p', {}, intro), rows, err,
      h('div', { className: 'actions' }, h('button', { type: 'button', className: 'btn', onclick: () => d.close() }, _('Annuleren')), go)));
    d.addEventListener('close', () => { d.remove(); resolve(null); });
    document.body.append(d);
    d.showModal();
  });
}

/** Follows a task until it is done, reports the result and passes it to done. */
export async function follow(task, done) {
  let t = task;
  const box = toast(`${srv(t.title)}: ${t.vmName}…`);
  while (t?.state === 'running') {
    await new Promise(r => setTimeout(r, 1200));
    try { t = (await api('GET', '/tasks')).find(x => x.id === task.id); } catch { /* volgende poging */ }
  }
  box.remove();
  if (t?.state === 'ok') toast(_('{0}: {1} – gelukt', srv(t.title), t.vmName) + (t.message ? ` (${srv(t.message)})` : ''), 'ok');
  else if (t) toast(_('{0}: {1} – mislukt. {2}', srv(t.title), t.vmName, srv(t.message) ?? ''), 'failed');
  done?.(t);
}
