import { get, post } from './api.js';
import { h, toast, ask } from './dom.js';

/**
 * "Close tasks that are already merged" (task 623): a toolbar button that shows only when some open tasks already have their work
 * in main. It asks first (the dialog names how many and what is never touched), closes them, then reloads the list.
 */
// The list repaints often and the check runs git for every task with a run: the answer is kept for a minute.
const cache = new Map();
const lookup = (key, path, fresh = false) => {
  const hit = cache.get(key);
  if (!fresh && hit && Date.now() - hit.at < 60000) return hit.value;
  const value = get(`${path}/merged`);
  cache.set(key, { at: Date.now(), value });
  value.catch(() => cache.delete(key));
  return value;
};

export function closeMergedButton(key, reload) {
  const path = `/projects/${encodeURIComponent(key)}/tasks`;
  // A text button (#860): the toolbar keeps "+ New task" as its one outlined button.
  const button = h('button', { type: 'button', class: 'bt g tb-btn', 'data-action': 'close-merged', hidden: true }, 'Close tasks that are already merged');
  const count = n => `${n} task${n === 1 ? '' : 's'}`;
  button.onclick = async () => {
    let found;
    try { found = await lookup(key, path, true); } catch (e) { toast(e.message, true); return; }
    const n = (found.tasks || []).length;
    if (!n) { toast('No open task is in the base branch yet.'); button.hidden = true; return; }
    const ok = await ask({
      title: `Close ${count(n)}?`, confirm: `Close ${count(n)}`,
      body: h('div', { class: 'muted' }, `Their branch is in ${found.baseBranch} with a passed gate. Parked, queued, running and draft tasks are not touched. Reopen works as usual.`),
    });
    if (!ok) return;
    try { const done = await post(`${path}/close-merged`, {}); toast(`Closed ${count(done.closed)}.`); button.hidden = true; cache.delete(key); await reload(); } catch (e) { toast(e.message, true); }
  };
  // The count decides whether the button is worth showing; a failure just leaves it hidden.
  lookup(key, path).then(found => { button.hidden = !((found && found.tasks) || []).length; button.title = `${(found.tasks || []).length} open tasks are already in ${found.baseBranch}`; }).catch(() => { button.hidden = true; });
  return button;
}
