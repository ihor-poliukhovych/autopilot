// A one-shot request from the command palette (task 675): "open the New task form on the Tasks page of this project,
// with this title". The palette sets it and goes to the Tasks page; the page takes it once after it has loaded.
let pending = null;

export function requestNewTask(key, title = '') {
  pending = { key, title: String(title ?? ''), at: Date.now() };
}

/** The request for this project, or null. It is taken once, and only when it is recent (a stale one is dropped). */
export function takeNewTask(key) {
  const p = pending;
  pending = null;
  return p && p.key === key && Date.now() - p.at < 15000 ? { title: p.title } : null;
}
