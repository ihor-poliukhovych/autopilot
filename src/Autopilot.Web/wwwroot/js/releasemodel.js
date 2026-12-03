// The release selector's rules, without the page (task 198). A project can define releases; the person picks one and the
// Tasks, Pipeline, Inbox and Pool lists follow it. The choice is remembered per project in the browser.
// Selections: a release name, 'all' (every task) or 'none' (tasks without a release).

export const ALL = 'all';
export const NONE = 'none';
const KEY = key => `release:${key}`;

/** The selector options: each release with its state and open count, then "No release" when some tasks have none, then "All releases". */
export function releaseOptions(info) {
  const releases = info?.releases ?? [];
  const items = releases.map(r => ({ value: r.name, label: r.name + (r.name === info.current ? ' (current)' : r.state === 'shipped' ? ' (shipped)' : ''), count: r.openTasks }));
  if (info?.withoutRelease > 0) items.push({ value: NONE, label: 'No release', count: info.withoutRelease });
  items.push({ value: ALL, label: 'All releases', count: null });
  return items;
}

function valid(value, info) {
  return value === ALL || (value === NONE && info.withoutRelease > 0) || (info.releases ?? []).some(r => r.name === value);
}

/** The selection to use: the remembered one if it still exists, else the current release, else all. A project without releases always shows all. */
export function chosenRelease(store, key, info) {
  if (!info || !(info.releases ?? []).length) return ALL;
  let saved = null;
  try { saved = store.getItem(KEY(key)); } catch { /* storage is optional */ }
  if (saved && valid(saved, info)) return saved;
  return info.current ?? ALL;
}

/**
 * The selection a project's counts in the header switcher use: the remembered one, else "current" (the server resolves it).
 * The switcher shows other projects, whose releases this page has not read, so the server checks the name.
 */
export function countsRelease(store, key) {
  let saved = null;
  try { saved = store.getItem(KEY(key)); } catch { /* storage is optional */ }
  return saved || 'current';
}

export function rememberRelease(store, key, value) {
  try { store.setItem(KEY(key), value); } catch { /* the choice then lasts only until the page is reloaded */ }
}

/** The address with the selection added; "all" adds nothing, so a project without releases sends the same requests as before. */
export function withRelease(url, selection) {
  if (!selection || selection === ALL) return url;
  return url + (url.includes('?') ? '&' : '?') + 'release=' + encodeURIComponent(selection);
}
