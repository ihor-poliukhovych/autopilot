import { post } from './api.js';
import { h, toast, undoToast, busy, ask } from './dom.js';

/**
 * The next-step bar of the task panel (D-087, docs/knowledge/ui/panel-actions.md): one bar under the number and title, the
 * same on the Task, Pipeline and System diff tabs. A coloured dot, a bold sentence, a muted line and the one next step as
 * `.bt.p`; a second `.bt` only for an agent-ready task (Start + Queue); the rest under a ⋯ menu. The state is the `next`
 * that `nextState` in pipeline.js returns. The model is pure (`barModel`); `nextBar` draws it and wires the buttons.
 */

const base = key => `/projects/${encodeURIComponent(key)}`;

/** The dot colour class of the bar for a state. */
const TONE = { 'not-triaged': 'idle', 'agent-ready': 'ready', stale: 'human', 'needs-human': 'human', 'pool-stopped': 'stopped',
  running: 'running', merged: 'done', closed: 'closed', queued: 'ready', triaging: 'running' };

/**
 * What the bar shows for a state, as plain data: { state, tone, sentence, line, primary, second, menu, stop }.
 * primary and second are { action, label, kind ('p' | 'bt' | 'dz'), disabled, title }; menu is a list of
 * { action, label, hint, danger, disabled, title } with { divider: true } between; `stop` is true for a running task
 * (only Stop, no ⋯).
 */
export function barModel(next, item = {}) {
  const state = next ? next.state : 'queued';
  const m = { state, tone: TONE[state] || 'idle', sentence: '', line: '', primary: null, second: null, menu: [], stop: false };
  const disabled = next && next.disabled ? next.disabled : null;
  switch (state) {
    case 'not-triaged':
      m.sentence = 'Not triaged yet'; m.line = 'Triage checks that an agent can do it alone.';
      m.primary = { action: 'triage', label: 'Triage', kind: 'p' }; break;
    case 'agent-ready':
      m.sentence = 'Ready for an agent';
      m.line = next.failed ? next.text : 'Start it now in a free slot, or queue it for the pool.';
      m.primary = { action: 'start', label: 'Start', kind: 'p', disabled, title: disabled };
      m.second = { action: 'queue', label: 'Queue', kind: 'bt', title: 'Add to the pool queue' }; break;
    case 'stale':
      m.sentence = 'The text changed after triage'; m.line = 'Re-triage before an agent takes it.';
      m.primary = { action: 'triage', label: 'Re-triage', kind: 'p' }; break;
    case 'needs-human':
      // No button: the pencil next to the title is the way into the text (D-087 rule 4).
      m.sentence = 'Waits on you'; m.line = next.why ? `Missing: ${next.why}` : 'Triage found something missing: open the task to see what.'; break;
    case 'pool-stopped':
      m.sentence = `Queued, the pool is ${/paused/.test(next.text) ? 'paused' : 'stopped'}`; m.line = 'The task starts when the pool runs.';
      m.primary = { action: 'run-pool', label: 'Run pool', kind: 'p' }; break;
    case 'triaging':
      m.sentence = 'Triage is running'; m.line = 'The result shows here when it ends.'; break;
    case 'running':
      m.sentence = `Running: ${next.step}`; m.line = next.since ? `since ${next.sinceText || next.since}` : '';
      m.stop = true; m.primary = { action: 'stop', label: 'Stop', kind: 'dz' }; return m;
    case 'merged':
      m.sentence = next.pr ? `Merged in PR #${next.pr}` : 'Merged'; m.line = 'Close the task when you have checked it.';
      m.primary = { action: 'close', label: 'Close task', kind: 'p' }; break;
    case 'closed':
      m.sentence = next.text; m.line = 'Reopen it to run it again.';
      m.primary = { action: 'reopen', label: 'Reopen', kind: 'bt' }; return m;
    default:
      m.sentence = item.inPool ? 'Queued in the pool' : 'No next step'; m.line = item.inPool ? 'The pool takes it in its turn.' : ''; break;
  }
  // The ⋯ menu, always in this order; Close task sits last, in red (a merged task has it as the primary already).
  m.menu = [
    { action: 'triage', label: 'Re-triage' },
    { action: 'start', label: 'Start now', hint: state === 'not-triaged' ? 'skip triage' : null, disabled, title: disabled },
    { action: 'queue', label: 'Queue', hint: 'add to the pool', disabled: item.inPool ? 'Already in the pool' : null, title: item.inPool ? 'Already in the pool' : null },
    ...(state === 'merged' ? [] : [{ divider: true }, { action: 'close', label: 'Close task', danger: true }])];
  return m;
}

/** The toast after a pause is lifted (also by Undo of a pause). */
export const RESUMED = 'Pause lifted. If no pool run is working, start it with Run pool.';

/** The question asked before a task is closed from ⋯. */
export const CLOSE_QUESTION = { title: 'Close this task?', body: 'The task leaves the open list. You can reopen it at any time.', confirm: 'Close task' };

/**
 * The bar element. `next` is what nextState returned (null draws a quiet bar). ctx: reload(), stopJob(button, job) (the confirm and
 * the stop of one job).
 */
export function nextBar(key, item, next, ctx = {}) {
  const m = barModel(next, item);
  const reload = ctx.reload || (async () => {});
  const tasks = () => import('./tasks.js');
  const id = encodeURIComponent(item.id);
  // `undo` ({ run, done }) gives the toast an Undo button, shown only after the request succeeded (task 674).
  const call = (button, path, done, undo) => busy(button, async () => {
    try {
      await post(`${base(key)}/tasks/${id}/${path}`);
      if (undo) undoToast(done, undo.run, { done: undo.done, after: reload }); else toast(done);
    } catch (e) { toast(e.message, true); }
    await reload();
  });
  // Close has a way back: Undo reopens the task.
  const closeUndo = { run: () => post(`${base(key)}/tasks/${id}/reopen`), done: `#${item.id} is open again.` };
  const run = {
    triage: ev => tasks().then(t => t.startTriage(ev.currentTarget, key, item.id, reload)),
    start: ev => tasks().then(t => t.startImplement(ev.currentTarget, key, item.id, reload)),
    queue: ev => tasks().then(t => t.addToPool(ev.currentTarget, key, item.id, reload)),
    reopen: ev => call(ev.currentTarget, 'reopen', 'Task reopened.'),
    close: ev => call(ev.currentTarget, 'close', 'Task closed.', closeUndo),
    stop: async ev => {
      if (next && next.job && ctx.stopJob) return ctx.stopJob(ev.currentTarget, next.job);
      // A pool slot has no job of its own: stopping it pauses the pool now, after a confirm.
      if (!(await ask({ title: 'Pause the pool now?', danger: true, confirm: 'Pause now', body: [h('p', {}, 'The pool stops the running tasks and keeps their work.')] }))) return;
      await busy(ev.currentTarget, async () => {
        try {
          await post(`${base(key)}/pool/pause`, { now: true });
          undoToast('The pool is pausing.', () => post(`${base(key)}/pool/resume`), { done: RESUMED, after: reload });
        } catch (e) { toast(e.message, true); }
        await reload();
      });
    },
  };
  const button = (spec, part) => spec.action === 'run-pool'
    // "Run pool" opens the confirm dialog of the Pool page (pool.js reads the /run address).
    ? h('a', { class: 'bt p', 'data-action': 'run-pool', 'data-part': part, href: `#/p/${encodeURIComponent(key)}/pool/run` }, spec.label)
    : h('button', { type: 'button', class: `bt${spec.kind === 'p' ? ' p' : spec.kind === 'dz' ? ' dz' : ''}`, 'data-action': spec.action === 'stop' ? 'stop-job' : spec.action,
      'data-part': part, disabled: !!spec.disabled, title: spec.title || null, onclick: ev => run[spec.action](ev) }, spec.label);

  const acts = h('span', { class: 'acts', 'data-part': 'next-acts' });
  if (m.primary) acts.append(button(m.primary, 'next-primary'));
  if (m.second) acts.append(button(m.second, 'next-second'));
  if (m.menu.length) {
    const menu = h('div', { class: 'menu', role: 'menu', 'data-part': 'next-menu', hidden: true });
    const more = h('button', { type: 'button', class: 'bt i', title: 'More', 'aria-label': 'More actions', 'aria-haspopup': 'menu', 'aria-expanded': 'false', 'data-part': 'next-more' }, '⋯');
    const wrap = h('span', { class: 'menu-wrap' }, more, menu);
    const isOpen = () => menu.getAttribute('hidden') === undefined || menu.getAttribute('hidden') === null;
    const set = open => {
      if (open) menu.removeAttribute('hidden'); else menu.setAttribute('hidden', '');
      more.setAttribute('aria-expanded', String(open));
    };
    const away = ev => { if (!wrap.contains || !wrap.contains(ev.target)) { set(false); document.removeEventListener('click', away); } };
    more.addEventListener('click', ev => {
      const open = !isOpen();
      set(open);
      if (open && document.addEventListener) { ev.stopPropagation?.(); document.addEventListener('click', away); }
    });
    for (const it of m.menu) {
      if (it.divider) { menu.append(h('hr', { role: 'separator' })); continue; }
      menu.append(h('button', { type: 'button', role: 'menuitem', class: it.danger ? 'mi dz' : 'mi', 'data-action': it.action === 'close' ? 'close-task' : it.action, disabled: !!it.disabled, title: it.title || null,
        onclick: async ev => {
          set(false);
          if (it.action !== 'close') return run[it.action](ev);
          const target = ev.currentTarget;
          if (await ask({ ...CLOSE_QUESTION, danger: true })) await call(target, 'close', 'Task closed.', closeUndo);
        } }, it.label, it.hint ? h('small', {}, it.hint) : null));
    }
    acts.append(wrap);
  }

  return h('div', { class: `nb ${m.tone}`, 'data-part': 'next-bar', 'data-state': m.state, role: 'status' },
    h('span', { class: 'dot', 'aria-hidden': 'true' }),
    h('span', { class: 'txt' }, h('b', { 'data-part': 'next-sentence' }, m.sentence), m.line ? h('span', { 'data-part': 'next-line' }, m.line) : null),
    acts);
}
