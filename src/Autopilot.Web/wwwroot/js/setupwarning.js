// The setup warning of a project that was added without a passing build and test (task 644), drawn above the Pool page.
// GET /projects/{key}/setup-warning says whether it is on; "Turn the warning off" lets the pool start the other tasks.
import { get, post } from './api.js';
import { h, toast, busy } from './dom.js';

/** The warning block for a project, or null when there is none. `read` and `turnOff` are the two calls (replaceable in tests). */
export async function setupWarning(key, { read = () => get(`/projects/${encodeURIComponent(key)}/setup-warning`), turnOff = () => post(`/projects/${encodeURIComponent(key)}/setup-warning/off`) } = {}) {
  let state;
  try { state = await read(); } catch { return null; }
  if (!state?.on) return null;
  const off = h('button', { type: 'button', 'data-part': 'setup-warning-off' }, 'Turn the warning off');
  const block = h('div', { class: 'banner warn', 'data-part': 'setup-warning', role: 'status' },
    h('p', {}, h('b', {}, 'Build and test do not pass yet. '),
      `The pool starts no other task of this project until the task "Set up build and test" (#${state.task}) is merged or you turn the warning off.`),
    h('div', { class: 'row' }, off));
  off.addEventListener('click', () => busy(off, async () => {
    try { await turnOff(); block.remove(); toast('The setup warning is off.'); } catch (e) { toast(e.message, true); }
  }));
  return block;
}
