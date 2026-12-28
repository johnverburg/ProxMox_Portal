import { h, api } from './lib.js';
import { _, srv, locale } from './i18n.js';

const names = () => ({ website: _('Website'), entra: 'Entra', hosts: 'Proxmox', ca: _('Proxmox-CA') });
const day = v => new Date(v).toLocaleDateString(locale, { dateStyle: 'medium' });
const rank = c => c.state === 'error' ? -1e6 : c.daysLeft;

/** Certificate blocks for administrators: green while valid, red from two weeks before the expiry date. */
export function certificates(box) {
  let info;
  const load = async refresh => { info = await api('GET', '/admin/certificates' + (refresh ? '?refresh=true' : '')); draw(); };
  const say = c => c.state === 'ok' ? day(c.notAfter) : c.state === 'expired' ? _('verlopen') : c.state === 'error' ? _('onbekend')
    : c.daysLeft < 1 ? _('verloopt vandaag') : c.daysLeft === 1 ? _('nog 1 dag') : _('nog {0} dagen', c.daysLeft);

  function draw() {
    // One block per kind; with different certificates on the hosts, the most urgent one counts.
    const worst = Object.keys(names()).map(k => info.items.filter(c => c.kind === k).sort((a, b) => rank(a) - rank(b))[0]).filter(Boolean);
    box.replaceChildren(...worst.map(c => h('button', {
      type: 'button', className: 'cert ' + (c.state === 'ok' ? 'good' : c.state === 'error' ? 'unknown' : 'bad'), onclick: open,
      title: c.notAfter ? _('Certificaat geldig tot {0}', day(c.notAfter)) : srv(c.error)
    }, h('b', {}, names()[c.kind]), ' ', say(c))));
  }

  function open() {
    const body = h('div'), check = h('button', { className: 'btn', type: 'button' }, _('Opnieuw controleren'));
    const d = h('dialog', { className: 'wide', 'aria-label': _('Certificaten') }, h('h2', {}, _('Certificaten')), body,
      h('div', { className: 'actions' }, h('button', { className: 'btn', type: 'button', onclick: () => d.close() }, _('Sluiten')), check));
    const show = () => body.replaceChildren(h('table', {}, h('thead', {}, h('tr', {}, [_('Waarvoor'), _('Certificaat'), _('Geldig tot')].map(t => h('th', {}, t)))),
      h('tbody', {}, info.items.map(c => h('tr', {},
        h('td', {}, h('strong', {}, names()[c.kind]), c.hosts.length > 0 && h('div', { className: 'muted small' }, c.hosts.length === 1 ? _('host {0}', c.hosts[0]) : _('hosts {0}', c.hosts.join(', ')))),
        h('td', { className: 'wrap' }, c.error ? srv(c.error) : [c.subject, h('div', { className: 'muted small' }, _('Uitgever: {0}', c.issuer)), h('div', { className: 'muted small mono' }, c.thumbprint)]),
        h('td', { className: 'nw' }, c.notAfter && day(c.notAfter), h('div', {}, h('span', { className: 'cert ' + (c.state === 'ok' ? 'good' : c.state === 'error' ? 'unknown' : 'bad') }, c.state === 'ok' ? _('nog {0} dagen', c.daysLeft) : say(c)))))))),
      h('p', {}, _('De nummers van de hosts volgen de volgorde in portal.json. Een vernieuwd certificaat verschijnt hier vanzelf, binnen vijf minuten.')),
      info.usesClientSecret ? h('p', {}, _('Voor Entra gebruik je een client secret. De vervaldatum daarvan kan de portal niet zien.')) : '',
      h('p', {}, h('a', { href: 'https://github.com/johnverburg/ProxMox_Portal#renewing-certificates', target: '_blank', rel: 'noreferrer' }, _('Zo vernieuw je een certificaat'))));
    check.onclick = async () => {
      check.disabled = true;
      try { await load(true); show(); } catch (e) { body.replaceChildren(h('p', { className: 'err', role: 'alert' }, e.message)); }
      check.disabled = false;
    };
    d.addEventListener('close', () => d.remove());
    show();
    document.body.append(d);
    d.showModal();
  }

  load(false).catch(() => {});
  setInterval(() => load(false).catch(() => {}), 300000);
  // Coming back to the window, for example after renewing one, shows the current state right away.
  let last = Date.now();
  document.addEventListener('visibilitychange', () => { if (!document.hidden && Date.now() - last > 30000) { last = Date.now(); load(true).catch(() => {}); } });
}
