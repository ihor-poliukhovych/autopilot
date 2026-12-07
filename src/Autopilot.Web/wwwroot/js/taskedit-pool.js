import { h, ask } from './dom.js';

/**
 * Adds to the pool. On unsaved changes asks 'Save first?' (Save and add / Cancel): confirmed saves, then adds;
 * declined does nothing. A saved task is added straight away. `prompt` is injectable for tests.
 * Returns true when the task was added.
 */
export async function requestAdd({ dirty, onSave, onAdd, prompt = ask }) {
  if (dirty) {
    const ok = await prompt({ title: 'Save first?', body: 'The task has unsaved changes. The pool runs the saved text.', confirm: 'Save and add', cancel: 'Cancel' });
    if (!ok) return false;
    if (onSave) await onSave();
  }
  if (onAdd) await onAdd();
  return true;
}

/**
 * The Pool section body. `state` is { inPool, position, total, parked, parkReason, lastRunId }.
 * Not in the pool: 'Not in the pool' and Add. In the pool: 'Position n of m' and Remove. Parked: an amber pill
 * with the reason and Unpark. A link to the last run shows when `lastRunId` and `projectKey` are given.
 * Returns the element with `update(next)` to redraw (`next` may carry `state` and/or `dirty`).
 */
export function PoolCard({ state = {}, dirty = false, projectKey, taskId, onChanged, onAdd, onRemove, onUnpark, onSave, prompt } = {}) {
  const el = h('div', { class: 'te-poolcard' });
  const cur = { state, dirty };

  const draw = () => {
    const s = cur.state || {};
    el.replaceChildren();
    if (s.parked) {
      el.append(h('div', { class: 'te-pool-row' },
        h('span', { class: 'chip warn te-parked' }, 'Parked'),
        s.parkReason ? h('span', { class: 'te-park-reason' }, s.parkReason) : null));
      el.append(h('button', { type: 'button', class: 'bt te-unpark', onclick: () => onUnpark && onUnpark() }, 'Unpark'));
    } else if (s.inPool) {
      el.append(h('p', { class: 'te-pool-pos' }, `Position ${s.position} of ${s.total}`));
      el.append(h('button', { type: 'button', class: 'bt te-remove', onclick: () => {
        if (onRemove) return onRemove();
        // No handler given: drop it with an Undo toast when the card knows its project and task.
        if (projectKey && taskId !== undefined && taskId !== null) return import('./pooldrop.js').then(m => m.dropFromPool({ projectKey, id: taskId, position: s.position, onChanged }));
        return undefined;
      } }, 'Remove'));
    } else {
      el.append(h('p', { class: 'te-pool-empty' }, 'Not in the pool'));
      el.append(h('button', { type: 'button', class: 'bt p te-add',
        onclick: () => requestAdd({ dirty: cur.dirty, onSave, onAdd, prompt }) }, 'Add'));
    }
    if (s.lastRunId !== undefined && s.lastRunId !== null && s.lastRunId !== '') {
      const href = projectKey ? `#/p/${encodeURIComponent(projectKey)}/runs/${encodeURIComponent(s.lastRunId)}` : `#/runs/${encodeURIComponent(s.lastRunId)}`;
      el.append(h('a', { class: 'te-last-run', href }, `Last run #${s.lastRunId}`));
    }
  };

  el.update = next => {
    if (next && 'state' in next) cur.state = next.state;
    if (next && 'dirty' in next) cur.dirty = next.dirty;
    draw();
  };
  draw();
  return el;
}
