import { UI, SERVER } from './en.js';

// The Dutch text is the key; en.js holds the English version. {0}, {1}… are filled in with the arguments.
function choose() {
  try { const s = localStorage.getItem('lang'); if (s === 'nl' || s === 'en') return s; } catch { /* opslag geblokkeerd */ }
  for (const l of navigator.languages ?? [navigator.language]) if (/^(nl|en)\b/i.test(l)) return l.slice(0, 2).toLowerCase();
  return 'en';
}
export const lang = choose();
export const locale = lang === 'en' ? 'en-GB' : 'nl';
document.documentElement.lang = lang;

const fill = (s, args) => s.replace(/\{(\d)\}/g, (m, i) => args[i] ?? '');
export const _ = (nl, ...args) => fill(lang === 'en' ? UI[nl] ?? SERVER[nl] ?? nl : nl, args);

/** Translates a text the server composed: an exact text, or one that fits a template such as "{0} moet tussen {1} en {2} liggen." */
const templates = Object.keys(SERVER).filter(k => k.includes('{0}'))
  .map(k => [new RegExp('^' + k.split(/\{\d\}/).map(p => p.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')).join('([\\s\\S]*?)') + '$'), SERVER[k]]);
export function srv(text) {
  if (lang !== 'en' || typeof text !== 'string') return text;
  if (Object.hasOwn(SERVER, text)) return SERVER[text];
  for (const [re, en] of templates) { const m = re.exec(text); if (m) return fill(en, m.slice(1).map(srv)); }
  return text;
}
/** Dutch log terms whose English text contains the search, so the English log can be searched in English. */
export const logTerms = q => lang !== 'en' || q.trim().length < 2 ? [] : Object.entries(SERVER).filter(([nl, en]) => !nl.includes('{') && nl.length < 40 && en.toLowerCase().includes(q.trim().toLowerCase())).map(e => e[0]).slice(0, 40);

/** Translates the fixed text of a page and fills the language switch. Call before anything dynamic is drawn. */
export function page() {
  document.title = _(document.title);
  const walk = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
  while (walk.nextNode()) { const n = walk.currentNode, s = n.data.trim(); if (s) n.data = n.data.replace(s, () => _(s)); }
  for (const e of document.querySelectorAll('[aria-label]')) e.setAttribute('aria-label', _(e.getAttribute('aria-label')));
  const choice = document.getElementById('lang');
  if (!choice) return;
  choice.value = lang;
  choice.onchange = () => {
    try { localStorage.setItem('lang', choice.value); } catch { /* keuze geldt dan niet blijvend */ }
    location.reload();
  };
}
