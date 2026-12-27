import { h, api, toast } from './lib.js';
import { _, srv } from './i18n.js';

/** The update button for administrators: shows whether there is a new version, and installs it on request. */
export function updates(chip) {
  let info;
  const label = () => {
    chip.hidden = false;
    chip.classList.toggle('new', !!info?.available);
    chip.textContent = info?.available ? _('Versie {0} beschikbaar', info.latest) : _('Updates');
  };
  const load = async refresh => { info = await api('GET', '/admin/update' + (refresh ? '?refresh=true' : '')); label(); };
  label();
  load(false).catch(() => {});
  setInterval(() => { if (!document.hidden) load(false).catch(() => {}); }, 3600000);

  chip.onclick = () => {
    const body = h('div'), actions = h('div', { className: 'actions' });
    const d = h('dialog', { 'aria-label': _('Updates') }, h('h2', {}, _('Updates')), body, actions);
    let closed = false;
    d.addEventListener('close', () => { closed = true; d.remove(); });
    const close = h('button', { className: 'btn', onclick: () => d.close() }, _('Sluiten'));
    const check = h('button', { className: 'btn', onclick: () => look(true) }, _('Opnieuw controleren'));
    const fail = e => body.replaceChildren(h('p', { className: 'err', role: 'alert' }, e.message));

    async function look(refresh) {
      check.disabled = true;
      body.replaceChildren(h('p', {}, _('Laden…')));
      actions.replaceChildren(check, close);
      try { await load(refresh); draw(); } catch (e) { fail(e); }
      check.disabled = false;
    }
    function draw() {
      const s = info.status, busy = info.waiting || (s?.state === 'running' && Date.now() - new Date(s.time) < 1800000);
      if (busy) return run(info.waiting ? null : s.to);
      body.replaceChildren(h('div', {}, h('p', {}, _('Geïnstalleerde versie: {0}', info.current)),
        info.error ? h('p', { className: 'err' }, srv(info.error)) : h('p', {}, info.available ? _('Nieuwe versie: {0}', info.latest) : _('Je hebt de nieuwste versie.')),
        s?.state === 'failed' && s.to !== info.current && h('div', { className: 'msg bad' }, _('De update naar {0} is mislukt.', s.to ?? '?'), ' ', srv(s.message)),
        s?.state === 'ok' && s.runInstaller && s.to === info.current && h('div', { className: 'msg' }, _('De updatehulp zelf is ook vernieuwd. Voer het installatiescript van deze versie een keer uit op de server.')),
        info.available && info.notes && h('div', { className: 'notes' }, info.notes),
        info.available && h('p', {}, info.canInstall ? _('De portal is tijdens de update ongeveer een minuut niet bereikbaar. Open consoles worden gesloten; VM\'s blijven gewoon aan.') : _('De updatehulp is niet geïnstalleerd. Voer het installatiescript opnieuw uit op de server.'))));
      actions.replaceChildren(close, check, info.available && info.canInstall ? h('button', { className: 'btn primary', onclick: start }, _('Nu bijwerken')) : '');
    }
    async function start(e) {
      e.target.disabled = true;
      const version = info.latest;
      try { await api('POST', '/admin/update', { version }); run(version); } catch (x) { fail(x); actions.replaceChildren(close, check); }
    }
    /** Follows the helper. The portal itself is away for a moment; failed calls are expected then. */
    async function run(version) {
      const steps = { wait: [10, _('Wachten op de updatehulp (hooguit een minuut)…')], download: [30, _('Downloaden…')], verify: [50, _('Controleren of het pakket echt is…')], install: [70, _('Installeren…')], check: [90, _('Nieuwe versie starten…')] };
      const text = h('p', { role: 'status' }), bar = h('i');
      const show = k => { text.textContent = steps[k][1]; bar.style.width = steps[k][0] + '%'; };
      body.replaceChildren(text, h('div', { className: 'progress' }, bar));
      actions.replaceChildren(close);
      show('wait');
      const began = Date.now(), before = info.status?.time; // an older result may still be there
      while (!closed) {
        await new Promise(r => setTimeout(r, 1500));
        let n;
        try { n = await api('GET', '/admin/update'); } catch { if (Date.now() - began > 600000) break; continue; }
        if (n.waiting) continue;
        const s = n.status;
        if (s?.state === 'running') { version ??= s.to; if (steps[s.step]) show(s.step); continue; }
        if (s?.state === 'ok' && s.time !== before && (!version || s.to === version)) {
          text.textContent = _('Bijgewerkt naar versie {0}. De pagina wordt vernieuwd…', s.to); bar.style.width = '100%';
          if (!s.runInstaller) toast(text.textContent, 'ok');
          return setTimeout(() => location.reload(), 1500);
        }
        if (s?.state === 'failed' && s.time !== before) { info = n; label(); return draw(); }
        if (Date.now() - began > 180000) break;
      }
      if (!closed) fail(new Error(_('De updatehulp antwoordt niet. Kijk op de server in Taakplanner naar "VM portal update".')));
    }
    document.body.append(d);
    d.showModal();
    look(false);
  };
}
