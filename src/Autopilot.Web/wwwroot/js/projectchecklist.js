// The project checklist (task 321), drawn above the Inbox and Tasks pages of a project until no item is open.
// GET /projects/{key}/checklist derives "done" from state that already exists; "Skip" and "Bring back" are stored per project.
import { get, post } from './api.js';
import { h, clear, toast, busy } from './dom.js';

const base = key => `/projects/${encodeURIComponent(key)}/checklist`;
const MARK = { done: 'Done', open: 'To do', skipped: 'Skipped' };

/** The checklist block of a project, or null when there is nothing to show (all items done or skipped, or the read failed). */
export async function projectChecklist(key, {
  read = () => get(base(key)),
  skip = id => post(`${base(key)}/${encodeURIComponent(id)}/skip`),
  restore = id => post(`${base(key)}/${encodeURIComponent(id)}/restore`),
} = {}) {
  let view;
  try { view = await read(); } catch { return null; }
  if (!view?.visible) return null;
  const block = h('section', { class: 'card onb-checklist', 'data-part': 'project-checklist', 'aria-label': 'Project checklist' });

  const change = async (button, action, id) => {
    await busy(button, async () => {
      try { draw(await action(id)); } catch (e) { toast(e.message, true); }
    });
  };

  const row = item => {
    const actions = h('div', { class: 'onb-actions' });
    if (item.state === 'open') {
      if (item.link) actions.append(h('a', { class: 'btn onb-btn', href: item.link, 'data-part': 'checklist-open' }, 'Open'));
      const skipButton = h('button', { type: 'button', class: 'onb-btn', 'data-part': 'checklist-skip' }, 'Skip');
      skipButton.addEventListener('click', () => change(skipButton, skip, item.id));
      actions.append(skipButton);
    } else if (item.state === 'skipped') {
      const back = h('button', { type: 'button', class: 'onb-btn', 'data-part': 'checklist-restore' }, 'Bring back');
      back.addEventListener('click', () => change(back, restore, item.id));
      actions.append(back);
    }
    return h('li', { class: `onb-item ${item.state}`, 'data-id': item.id, 'data-state': item.state },
      h('span', { class: 'onb-mark', 'data-part': 'checklist-mark' }, MARK[item.state] ?? item.state),
      h('div', { class: 'onb-text' }, h('b', {}, item.title), h('div', { class: 'muted small' }, item.detail)),
      actions);
  };

  function draw(next) {
    clear(block);
    if (!next.visible) { block.remove(); return; }
    const left = next.items.filter(i => i.state === 'open').length;
    block.append(h('h2', {}, 'Finish setting up this project'),
      h('p', { class: 'muted small' }, `${left} of ${next.items.length} still to do. This list goes away when every item is done or skipped.`));
    const list = h('ul', { class: 'onb-list' });
    for (const item of next.items) list.append(row(item));
    block.append(list);
  }

  draw(view);
  return block;
}
