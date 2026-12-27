import RFB from '/novnc/core/rfb.js';
import { api } from './lib.js';
import { _, page } from './i18n.js';

page();
const $ = id => document.getElementById(id), vmid = new URLSearchParams(location.search).get('vm');
let rfb, busy = false;
const say = (t, again = false) => { $('state').textContent = t; $('again').hidden = !again; };

async function connect() {
  if (busy) return;
  busy = true; say(_('Verbinden…'));
  try {
    if (!/^\d+$/.test(vmid)) throw new Error(_('Onbekende VM.'));
    const vm = await api('GET', `/vms/${vmid}`);
    $('name').textContent = vm.name; document.title = `${vm.name} – console`;
    const c = await api('POST', `/vms/${vmid}/console`);
    rfb?.disconnect();
    $('screen').replaceChildren();
    const r = rfb = new RFB($('screen'), `${location.origin.replace(/^http/, 'ws')}/ws/console/${c.id}`, { credentials: { password: c.password }, wsProtocols: ['binary'] });
    r.scaleViewport = true; r.background = '#1c1c1f';
    r.addEventListener('connect', () => { say(_('Verbonden')); r.focus(); });
    r.addEventListener('disconnect', () => { if (r === rfb) say(_('Verbinding gesloten'), true); });
    r.addEventListener('securityfailure', () => say(_('De VM weigert de verbinding'), true));
  } catch (e) { say(e.message, true); }
  busy = false;
}
$('again').onclick = connect;
$('cad').onclick = () => { rfb?.sendCtrlAltDel(); rfb?.focus(); };
$('full').onclick = () => document.fullscreenElement ? document.exitFullscreen() : document.documentElement.requestFullscreen();
$('type').onclick = () => { $('text').value = ''; $('paste').showModal(); };
$('paste').onclose = async () => {
  if ($('paste').returnValue !== 'yes') return;
  const shifted = '~!@#$%^&*()_+{}|:"<>?', codes = { ' ': 'Space', '-': 'Minus', '_': 'Minus', '=': 'Equal', '+': 'Equal', '[': 'BracketLeft', '{': 'BracketLeft', ']': 'BracketRight', '}': 'BracketRight', '\\': 'Backslash', '|': 'Backslash', ';': 'Semicolon', ':': 'Semicolon', "'": 'Quote', '"': 'Quote', '`': 'Backquote', '~': 'Backquote', ',': 'Comma', '<': 'Comma', '.': 'Period', '>': 'Period', '/': 'Slash', '?': 'Slash', '!': 'Digit1', '@': 'Digit2', '#': 'Digit3', $: 'Digit4', '%': 'Digit5', '^': 'Digit6', '&': 'Digit7', '*': 'Digit8', '(': 'Digit9', ')': 'Digit0' };
  for (const ch of $('text').value.replace(/\r/g, '')) {
    if (ch === '\n') rfb.sendKey(0xff0d, 'Enter');
    else {
      const shift = /[A-Z]/.test(ch) || shifted.includes(ch), cp = ch.codePointAt(0), code = codes[ch] ?? (/[a-z]/i.test(ch) ? 'Key' + ch.toUpperCase() : /\d/.test(ch) ? 'Digit' + ch : null);
      if (shift) rfb.sendKey(0xffe1, 'ShiftLeft', true);
      rfb.sendKey(cp < 0x100 ? cp : 0x01000000 + cp, code);
      if (shift) rfb.sendKey(0xffe1, 'ShiftLeft', false);
    }
    await new Promise(r => setTimeout(r, 12));
  }
  $('text').value = ''; rfb.focus();
};
$('power').onchange = async e => {
  const o = e.target, a = o.value, t = o.selectedOptions[0].textContent; o.value = '';
  if (!a || !confirm(`${t}: ${$('name').textContent}?` + (a === 'reset' || a === 'stop' ? '\n' + _('Niet-opgeslagen werk gaat verloren.') : ''))) return;
  try { await api('POST', `/vms/${vmid}/power`, { action: a }); say(t + '…', a === 'start'); } catch (x) { say(x.message, true); }
};
connect();
