import { del, post } from './api.js';
import { toast, undoToast } from './dom.js';

/**
 * Drops a task from the pool (DELETE pool/{id}) and, after the request succeeded, shows an Undo toast (task 674). Undo puts it
 * back (POST pool with its id) and, when the old position was known, moves it there (POST pool/{id}/move); without a position
 * it goes to the end of the queue. A failed delete shows the red toast and no Undo. `onChanged()` reloads the view after the
 * drop and after Undo. Returns true when the task was dropped.
 */
export async function dropFromPool({ projectKey, id, position, onChanged }) {
  const base = `/projects/${encodeURIComponent(projectKey)}/pool`;
  const key = encodeURIComponent(id);
  try { await del(`${base}/${key}`); } catch (e) { toast(e.message, true); return false; }
  undoToast(`#${id} is out of the pool.`, async () => {
    await post(base, { id: String(id) });
    if (Number.isInteger(position) && position > 0) await post(`${base}/${key}/move`, { position });
  }, { done: `#${id} is back in the pool.`, after: onChanged });
  if (onChanged) await onChanged();
  return true;
}
