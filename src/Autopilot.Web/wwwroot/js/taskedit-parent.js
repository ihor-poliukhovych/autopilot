import { h, toast } from './dom.js';
import { post as apiPost } from './api.js';

/** The endpoint path of a move: POST /projects/{key}/tasks/{id}/parent. */
export const parentUrl = (projectKey, id) => `/projects/${encodeURIComponent(projectKey)}/tasks/${encodeURIComponent(id)}/parent`;

/**
 * Parent group select: one option per group, shown as '#id title' with its path, the current parent preselected.
 * `groups` is [{ id, title, path }]. Move posts { parentId } to the existing parent endpoint and is disabled
 * while the selection equals the current parent. After a move the chosen group becomes the current parent and
 * `onMoved(parentId)` runs. `post` and `notify` are injectable for tests.
 */
export function ParentSelect({ groups = [], parentId = null, projectKey, taskId, onMoved, post = apiPost, notify = toast } = {}) {
  let current = parentId === null || parentId === undefined ? '' : String(parentId);
  let moving = false;
  const el = h('div', { class: 'te-parent' });
  const select = h('select', { class: 'te-parent-select', 'aria-label': 'Parent group' },
    h('option', { value: '' }, 'No group'),
    groups.map(g => h('option', { value: String(g.id) }, g.path ? `#${g.id} ${g.title} (${g.path})` : `#${g.id} ${g.title}`)));
  const move = h('button', { type: 'button', class: 'sm te-parent-move', onclick: () => run() }, 'Move');

  const sync = () => { move.disabled = moving || select.value === current || select.value === ''; };
  select.value = current;
  select.addEventListener('change', sync);

  async function run() {
    if (move.disabled) return false;
    const chosen = select.value;
    moving = true; sync();
    try {
      await post(parentUrl(projectKey, taskId), { parentId: Number(chosen) });
      current = chosen;
      if (notify) notify('Moved.');
      if (onMoved) onMoved(Number(chosen));
      return true;
    } catch (e) {
      if (notify) notify(e.message, true);
      return false;
    } finally { moving = false; sync(); }
  }

  el.append(select, move);
  el.select = select;
  el.moveButton = move;
  el.move = run;
  sync();
  return el;
}
