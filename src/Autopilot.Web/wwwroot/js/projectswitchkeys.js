// Keyboard rules and the remembered choice of the project switcher. Pure (the store is passed in) so Node can test it.

export const STORE_KEY = 'autopilot-project';

/** The shortcut that opens the popover: Ctrl+K or Alt+P (not while typing in a field other than the switcher). */
export function isOpenShortcut(e) {
  const k = String(e.key ?? '').toLowerCase();
  if (e.ctrlKey && !e.altKey && !e.metaKey && k === 'k') return true;
  if (e.altKey && !e.ctrlKey && !e.metaKey && k === 'p') return true;
  return false;
}

/** What a key does inside the open list: { move: newIndex } | { pick: index } | { close: true } | null. */
export function listKeyAction(key, index, count) {
  if (key === 'Escape') return { close: true };
  if (count <= 0) return null;
  if (key === 'ArrowDown') return { move: index < 0 ? 0 : (index + 1) % count };
  if (key === 'ArrowUp') return { move: index <= 0 ? count - 1 : index - 1 };
  if (key === 'Home') return { move: 0 };
  if (key === 'End') return { move: count - 1 };
  if (key === 'Enter') return index >= 0 && index < count ? { pick: index } : null;
  return null;
}

export function rememberProject(store, key) {
  try { if (key) store.setItem(STORE_KEY, key); } catch { /* not remembered */ }
}

export const RECENT_KEY = 'autopilot-project-recent';

/** key -> time of last use. */
export function readRecent(store) {
  try {
    const v = JSON.parse(store.getItem(RECENT_KEY) ?? '{}');
    return v && typeof v === 'object' && !Array.isArray(v) ? v : {};
  } catch { return {}; }
}

/** Stores that the project was used now, so it sorts first. */
export function touchRecent(store, key, now = Date.now()) {
  if (!key) return;
  try { store.setItem(RECENT_KEY, JSON.stringify({ ...readRecent(store), [key]: now })); } catch { /* not remembered */ }
}

/** The address a bare start (no hash) goes to: the project chosen last time. Null for any other address or no choice. */
export function startRedirect(hash, store, projects) {
  if (hash !== '' && hash !== undefined && hash !== null) return null;
  const last = rememberedProject(store, projects);
  return last ? `#/p/${encodeURIComponent(last)}/inbox` : null;
}

/** The remembered key when that project still exists, else null. */
export function rememberedProject(store, projects) {
  try {
    const key = store.getItem(STORE_KEY);
    return key && (projects ?? []).some((p) => p.key === key) ? key : null;
  } catch { return null; }
}
