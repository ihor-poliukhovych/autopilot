import { h, toast } from './dom.js';
import { post } from './api.js';

/**
 * The Spec tab body of a task. `spec` is the task's `spec` from the detail:
 * { isUi, hasMockup, noMockupLabel, hasSpec, mockup, requirements[], uxAndUi[], decisions: [{ question, answer }] }.
 * Shows the Requirements, UX and UI, Mockup and Decided by Autopilot parts, a chip for the kind of task and, at the foot,
 * the 'Add to the pool' button (the same pool request as the task list: POST /projects/<key>/pool). A UI task without a mockup
 * says that the Spec step makes it first. `addToPool()` is injectable for tests; `projectKey` and `id` build the default.
 */
export function specPanel({ spec, projectKey, id, addToPool, onAdded } = {}) {
  const s = spec || {};
  const add = addToPool || (() => post(`/projects/${encodeURIComponent(projectKey)}/pool`, { id: String(id) }));
  const el = h('div', { class: 'te-spec', 'data-part': 'te-spec' });
  const kind = s.isUi
    ? h('span', { class: 'chip te-spec-kind', 'data-part': 'te-spec-kind' }, 'UI task')
    : h('span', { class: 'chip te-spec-kind', 'data-part': 'te-spec-kind' }, 'Not a UI task');
  el.append(h('div', { class: 'te-spec-head' }, h('h3', { class: 'te-spec-title' }, 'Spec'), kind));

  const list = (items, empty) => (items && items.length
    ? h('ul', { class: 'te-spec-list' }, items.map(t => h('li', {}, t)))
    : h('p', { class: 'te-empty muted' }, empty));
  const part = (name, body) => h('div', { class: 'te-spec-part', 'data-part': `te-spec-${name.toLowerCase().replace(/[^a-z]+/g, '-')}` },
    h('h4', { class: 'te-spec-label' }, name), body);

  if (s.hasSpec) {
    el.append(part('Requirements', list(s.requirements, 'None.')));
    if (s.isUi) el.append(part('UX and UI', list(s.uxAndUi, 'None.')));
    el.append(part('Mockup', s.mockup
      ? h('div', { class: 'te-spec-shot mono', 'data-part': 'te-spec-mockup-path' }, s.mockup)
      : h('p', { class: 'te-empty muted' }, s.noMockupLabel ? 'Not needed (label mockup:none-needed).' : 'None.')));
    el.append(part('Decided by Autopilot', s.decisions && s.decisions.length
      ? h('ul', { class: 'te-spec-list' }, s.decisions.map(d => h('li', {}, h('span', { class: 'muted' }, 'Question: '), d.question, ' ', h('span', { class: 'muted' }, 'Answer: '), d.answer)))
      : h('p', { class: 'te-empty muted' }, 'Nothing was left open.')));
  } else {
    el.append(h('p', { class: 'te-empty muted', 'data-part': 'te-spec-empty' },
      s.isUi && !s.hasMockup
        ? 'No Spec yet. The Spec step writes it, with a mockup, before the task is built.'
        : 'No Spec yet.'));
  }

  const button = h('button', { type: 'button', class: 'bt p te-spec-add', 'data-part': 'te-spec-add' }, 'Add to the pool');
  button.addEventListener('click', async () => {
    button.disabled = true;
    try { await add(); toast('Added to the pool.'); if (onAdded) onAdded(); }
    catch (e) { toast((e && e.message) || 'Could not add the task to the pool.', true); }
    finally { button.disabled = false; }
  });
  const foot = h('div', { class: 'te-spec-foot' });
  if (s.isUi && !s.hasMockup) foot.append(h('span', { class: 'chip pill warn', 'data-part': 'te-spec-nomockup' }, 'No mockup yet'));
  foot.append(button);
  if (s.isUi && !s.hasMockup) foot.append(h('span', { class: 'te-spec-hint muted' }, 'The Spec step makes the mockup first.'));
  el.append(foot);
  return el;
}
