// Task 662: the theme is one icon button. It shows the current theme (moon for dark, sun for light) and a click switches
// to the other one. Until the first click the page follows the system theme; after it the choice is remembered.
const KEY = 'autopilot-theme';
const MOON = 'M13 9.5A5.5 5.5 0 0 1 6.5 3 5.5 5.5 0 1 0 13 9.5z';
const SUN = 'M8 5.2a2.8 2.8 0 1 0 0 5.6 2.8 2.8 0 0 0 0-5.6zM8 1v2M8 13v2M1 8h2M13 8h2M3 3l1.4 1.4M11.6 11.6 13 13M3 13l1.4-1.4M11.6 4.4 13 3';

/** The theme that is shown now: the stored choice, else the system's. */
export function effectiveTheme(stored, systemDark) { return stored === 'light' || stored === 'dark' ? stored : (systemDark ? 'dark' : 'light'); }
/** The theme a click switches to. */
export function otherTheme(current) { return current === 'dark' ? 'light' : 'dark'; }

function icon(theme) {
  if (typeof document.createElementNS !== 'function') return document.createElement('span');
  const ns = 'http://www.w3.org/2000/svg';
  const svg = document.createElementNS(ns, 'svg');
  for (const [k, v] of Object.entries({ width: '16', height: '16', viewBox: '0 0 16 16', 'aria-hidden': 'true' })) svg.setAttribute(k, v);
  const path = document.createElementNS(ns, 'path');
  for (const [k, v] of Object.entries({ d: theme === 'dark' ? MOON : SUN, fill: 'none', stroke: 'currentColor', 'stroke-width': '1.5', 'stroke-linecap': 'round' })) path.setAttribute(k, v);
  svg.append(path);
  return svg;
}

/** Wires the button: `storage` is localStorage, `media` the prefers-color-scheme: dark query. Returns { current(), toggle() }. */
export function themeButton(button, { root = document.documentElement, storage = globalThis.localStorage, media = globalThis.matchMedia?.('(prefers-color-scheme: dark)') } = {}) {
  const read = () => { try { return storage.getItem(KEY); } catch { return null; } };
  const current = () => effectiveTheme(root.dataset.theme || read(), media?.matches === true);
  const draw = () => {
    const now = current();
    const next = otherTheme(now);
    button.dataset.theme = now;
    button.title = `${now === 'dark' ? 'Dark' : 'Light'} theme: switch to ${next}`;
    button.setAttribute('aria-label', `Switch to ${next} theme`);
    button.replaceChildren(icon(now));
  };
  const toggle = () => {
    const next = otherTheme(current());
    root.dataset.theme = next;
    try { storage.setItem(KEY, next); } catch { /* the choice just is not remembered */ }
    draw();
    return next;
  };
  const stored = read();
  if (stored === 'light' || stored === 'dark') root.dataset.theme = stored;
  button.addEventListener('click', toggle);
  media?.addEventListener?.('change', draw);
  draw();
  return { current, toggle, draw };
}
