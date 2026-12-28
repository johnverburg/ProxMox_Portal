// Loaded in the head, before anything is drawn, so that a page never flashes in the wrong colours.
// Without a choice the portal follows the light or dark setting of the computer.
(() => {
  const root = document.documentElement, system = matchMedia('(prefers-color-scheme: dark)');
  const stored = () => { try { const t = localStorage.getItem('theme'); return t === 'default' || t === 'dark' ? t : null; } catch { return null; } };
  const apply = theme => {
    root.dataset.theme = theme ?? stored() ?? (system.matches ? 'dark' : 'default');
    const choice = document.getElementById('theme');
    if (choice) choice.value = root.dataset.theme;
  };
  apply();
  system.addEventListener('change', () => apply());
  addEventListener('storage', e => { if (e.key === 'theme' || e.key === null) apply(); }); // other open windows, such as consoles
  addEventListener('DOMContentLoaded', () => {
    apply();
    document.getElementById('theme')?.addEventListener('change', e => {
      try { localStorage.setItem('theme', e.target.value); } catch { /* keuze geldt dan alleen voor deze pagina */ }
      apply(e.target.value);
    });
  });
})();
