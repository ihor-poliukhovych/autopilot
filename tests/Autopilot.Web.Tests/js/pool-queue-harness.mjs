// Runs the real Pool page (pool.js) and drives the queue the way a person does: drag a row, use the keyboard, and see the
// row go back when the move fails. (#648)  Usage: node pool-queue-harness.mjs <scenario> <js folder>. Prints one JSON object.
import { FakeElement, FakeNode, FakeText } from './fakedom.mjs';

globalThis.Node = FakeNode;
globalThis.CSS = { escape: s => s };
const toasts = new FakeElement('div');
const askDialog = new FakeElement('dialog');
globalThis.document = {
  body: new FakeElement('body'), createElement: t => new FakeElement(t), createTextNode: t => new FakeText(t), createElementNS: (ns, t) => new FakeElement(t),
  getElementById: id => (id === 'toasts' ? toasts : id === 'dialog' ? askDialog : null), addEventListener() {}, removeEventListener() {}, hidden: false, activeElement: null,
};
document.body.parentNode = null;
// Every row is 34px high and stacked in the order of the list.
FakeElement.prototype.getBoundingClientRect = function () { const i = this.parentNode ? this.parentNode.children.indexOf(this) : 0; return { top: i * 34, height: 34 }; };

const settings = { concurrency: 2, maxConcurrency: 4, overlap: 'off', serialPaths: [], unattended: false, masterEnabled: false, maxAgentRuns: 0, stopAtUsagePercent: 80, integrationEnabled: true, selfCheckMinutes: 20, alwaysAsk: [], defaults: {} };
// The server's order: 1 to 4. A move puts the task at the position of the task it lands on, like the real endpoint.
let order = [['11', 'First'], ['12', 'Second'], ['13', 'Third'], ['14', 'Fourth']];
const posts = [];
const scenarioName = process.argv[2];
const dashData = scenarioName === 'dash' || scenarioName === 'dashOk';
const problem = scenarioName === 'dash' || scenarioName === 'dashWarn'
  ? { selfCheck: { intervalMinutes: 20, stale: false, nextAt: new Date(Date.now() + 600000).toISOString(), last: { verdict: scenarioName === 'dash' ? 'problem' : 'warning', reason: '3 of 4 slots idle', action: 'start the pool', at: new Date(Date.now() - 600000).toISOString() } } }
  : {};
let failMoves = false;
// #664: a run in a paused sub-status with or without a pause record.
const pausedStatus = {
  resumeSub: { busy: true, status: 'Running', subStatus: 'PausedInfrastructure', pause: null },
  resumeSubBudget: { busy: true, status: 'Running', subStatus: 'PausedBudget', pause: null },
  resumeSubUsage: { busy: false, status: 'Running', subStatus: 'PausedInfrastructure', pause: null,
    timeline: [{ time: new Date().toISOString(), event: 'PauseInfrastructure', detail: "The Claude subscription's usage limit is reached. Wait until it resets, then try again. Paused 2 hours." }] },
  resumeWorking: { busy: true, status: 'Running', subStatus: 'Working', pause: null },
  resumeAccount: { busy: true, status: 'Running', subStatus: 'PausedInfrastructure', pause: { reason: 'Signed out', accountProblem: true, retryAt: null } },
  resumeRecord: { busy: true, status: 'Running', subStatus: 'PausedInfrastructure', pause: { reason: 'A tool failed.', accountProblem: false, retryAt: null } },
  // #858: "Pause now" with nothing running any more, "Pause pool" while a task still finishes, and a working run.
  pauseNow: { busy: false, status: 'Paused', subStatus: 'None', pause: { reason: 'Paused by a person, running tasks stopped', stopsRunning: true, accountProblem: false, retryAt: null, createdAt: '2026-12-07T14:02:00Z' } },
  pausing: { busy: true, status: 'Paused', subStatus: 'finishing current tasks', pause: { reason: 'Paused by a person', stopsRunning: false, accountProblem: false, retryAt: null, createdAt: '2026-12-07T14:02:00Z' },
    slots: [{ id: '11', state: 'running', title: 'First', stage: 'implement', since: new Date().toISOString() }] },
  running: { busy: true, status: 'Running', subStatus: 'Working', slots: [{ id: '11', state: 'running', title: 'First', stage: 'implement', since: new Date().toISOString() }] },
  slotStop: { busy: true, status: 'Running', subStatus: 'Working', slots: [{ id: '11', state: 'running', title: 'First', stage: 'implement', since: new Date().toISOString() }] },
  // #858: task signals become ⚠ marks on the rows; #99 is in neither table.
  signals: { busy: true, status: 'Running', subStatus: 'Working', slots: [{ id: '11', state: 'running', title: 'First', stage: 'implement', since: new Date().toISOString() }],
    taskSignals: [
      { taskId: '11', kind: 'no-commit', verdict: 'warning', at: new Date(Date.now() - 30 * 60000).toISOString() },
      { taskId: '12', kind: 'budget-half', verdict: 'warning', at: new Date(Date.now() - 120 * 60000).toISOString() },
      { taskId: '12', kind: 'budget-half', verdict: 'warning', at: new Date(Date.now() - 60 * 60000).toISOString() },
      { taskId: '12', kind: 'same-finding', verdict: 'warning', at: new Date(Date.now() - 10 * 60000).toISOString() },
      { taskId: '12', kind: 'gate-without-approve', verdict: 'warning', at: new Date(Date.now() - 300 * 60000).toISOString() },
      { taskId: '99', kind: 'no-commit', verdict: 'warning', at: new Date().toISOString() },
      { taskId: '99', kind: 'budget-half', verdict: 'warning', at: new Date().toISOString() }],
    timeline: [{ time: new Date().toISOString(), event: 'Enqueue' }, { time: new Date().toISOString(), event: 'TaskSignal', taskId: '99', detail: 'budget' }] },
  needsAnswer: { waiting: [{ id: '12', group: 'you', code: 'owner-only', waitsFor: null, text: 'the owner decides' }] },
}[scenarioName] ?? {};
if (scenarioName === 'empty') order = [];
const calls = []; // #858: pause, resume, stop, remove and add, in the order they were sent
const statusBody = () => ({
  status: 'Idle', subStatus: '', busy: false, pause: null, queue: order.map(([id, title]) => ({ id, title, readiness: 'ready' })), slots: [], parked: [], settings,
  integration: { enabled: true, baseBranch: 'main', branch: 'integration/x', merges: [] }, agentRunsToday: 0, waitCounts: { slot: 4, you: 0, other: 0, pool: 0 }, progress: { done: 0, total: 4, inRun: 0 },
  timeline: [{ time: new Date().toISOString(), event: 'Enqueue' }], estimate: null,
  ...(dashData ? {
    waitCounts: { slot: 2, you: 2, otherTask: 1, pool: 0 }, progress: { done: 3, total: 8, inRun: 1 }, agentRunsToday: 7,
    waiting: [{ id: '11', group: 'you', code: 'owner-only', waitsFor: null, text: 'parked' }, { id: '12', group: 'you', code: 'owner-only', waitsFor: null, text: 'parked' }, { id: '13', group: 'otherTask', code: 'depends-on', waitsFor: '99', text: 'waits for #99' }],
  } : {}),
  ...problem,
  ...pausedStatus,
  ...signalStatus,
});
// #830: the raw task signals stay in the status; inboxSignals is the number of signal items in the Inbox.
const signalCount = /^signals(\d)$/.exec(scenarioName)?.[1];
const signalStatus = signalCount === undefined ? {} : {
  inboxSignals: Number(signalCount),
  taskSignals: ['11', '12'].map(taskId => ({ taskId, kind: 'budget-half', verdict: 'warning', head: 'abc', at: new Date().toISOString(), facts: ['half used'], evidence: [] })),
};
const json = (body, status = 200) => ({ ok: status < 400, status, headers: { get: () => null }, text: async () => JSON.stringify(body) });
globalThis.fetch = async (url, options = {}) => {
  const path = String(url).split('?')[0];
  if (options.method === 'POST' && /\/pool\/[^/]+\/move$/.test(path)) {
    const id = /\/pool\/([^/]+)\/move$/.exec(path)[1];
    const body = JSON.parse(options.body);
    posts.push({ id, position: body.position });
    if (failMoves) return json({ error: 'The pool is busy.' }, 409);
    const from = order.findIndex(r => r[0] === id);
    const [row] = order.splice(from, 1);
    order.splice(body.position - 1, 0, row);
    return json({});
  }
  if (options.method === 'POST' && path.endsWith('/pool/pause')) { calls.push('pause ' + (options.body ?? '')); return json(statusBody()); }
  if (options.method === 'POST' && /\/pool\/slots\/[^/]+\/stop$/.test(path)) { calls.push('stop ' + /slots\/([^/]+)\/stop/.exec(path)[1]); return json({ stopped: true }); }
  if (options.method === 'POST' && path.endsWith('/pool/run')) { calls.push('run'); return json({ pid: 1 }); }
  if (options.method === 'DELETE' && /\/pool\/[^/]+$/.test(path)) {
    const id = /\/pool\/([^/]+)$/.exec(path)[1];
    calls.push('remove ' + id);
    order = order.filter(r => r[0] !== id);
    return json({ removed: true });
  }
  if (options.method === 'POST' && path.endsWith('/pool')) {
    const { id } = JSON.parse(options.body);
    calls.push('add ' + id);
    order.push([id, 'Back']);
    return json({ added: true });
  }
  if (options.method === 'POST' && path.endsWith('/pool/resume')) { calls.push('resume'); posts.push({ resume: path }); return json({ resumed: false, started: true, message: 'Pause lifted and pool run started. Follow it on the Pipeline page.' }); }
  if (path.endsWith('/pool/status')) return json(statusBody());
  if (path.endsWith('/pool/tasks')) return json({ counts: null });
  if (path.endsWith('/pool/models')) return json({ model: '', effort: '', knownModels: [], efforts: [], roles: [], problems: [] });
  if (path.endsWith('/autopilot-mode')) return json({ enabled: false, stayHuman: [] });
  if (path.endsWith('/schedule')) return json({ set: false });
  if (path.endsWith('/pool')) return json(order.map(([id, title], i) => ({ id, title, position: i + 1 })));
  return json({});
};

const [, , scenario, jsDir] = process.argv;
const { pathToFileURL } = await import('node:url');
const { join } = await import('node:path');
const poolPage = await import(pathToFileURL(join(jsDir, 'pool.js')).href);
const tick = async () => { for (let i = 0; i < 12; i++) await new Promise(r => setImmediate(r)); };
const view = new FakeElement('div');
const stop = await poolPage.render({ view, key: 'demo', rest: [] });
document.body.replaceChildren(view);
const ids = () => view.querySelectorAll('.pool-q').map(r => r.getAttribute('data-id'));
const list = () => view.querySelector('.pool-q-list');
const row = id => view.querySelector(`.pool-q[data-id="${id}"]`);
const drag = async (id, fromY, toY, { release = true } = {}) => {
  const target = row(id).querySelector('.ttl');
  target.fire('pointerdown', { button: 0, pointerId: 1, pointerType: 'mouse', clientY: fromY });
  list().fire('pointermove', { pointerId: 1, clientY: (fromY + toY) / 2 });
  list().fire('pointermove', { pointerId: 1, clientY: toY });
  if (release) list().fire('pointerup', { pointerId: 1, clientY: toY });
  await tick();
};
const key = async (id, k) => { const r = row(id); const e = r.fire('keydown', { key: k, altKey: true, target: r }); await tick(); return e.prevented; };
const out = {};

if (scenario === 'shape') {
  out.ids = ids();
  out.handles = view.querySelectorAll('.pool-q-handle').length;
  out.menus = view.querySelectorAll('.pool-kebab').length;
  out.header = view.querySelector('[data-part="pool-status"]').textContent.replace(/\s+/g, ' ');
}
if (dashData) {
  const text = el => el.textContent.replace(/\s+/g, ' ');
  const part = name => view.querySelector(`[data-part="${name}"]`);
  const legend = view.querySelectorAll('[data-part="pool-legend"]');
  out.header = text(part('pool-status'));
  out.dash = text(part('pool-dash'));
  out.strip = part('pool-selfcheck-problem') ? text(part('pool-selfcheck-problem')) : null;
  out.why = view.querySelectorAll('.why').length;
  out.legend = legend.map(a => text(a) + (a.getAttribute('href') ? ' -> ' + a.getAttribute('href') : ' (filter)'));
  out.tiles = view.querySelectorAll('.tile').map(tile => text(tile.querySelector('.k')));
  out.youTile = text(part('pool-tile-you'));
  out.youHref = part('pool-tile-you').getAttribute('href');
  out.meta = text(part('pool-meta'));
  out.bar = view.querySelectorAll('.pool-bar span').length;
  legend.find(a => text(a).includes('wait for another task')).click();
  await tick();
  out.filtered = ids();
  out.chip = part('pool-q-filter') ? text(part('pool-q-filter')) : null;
}
if (scenario === 'dashWarn') {
  const dash = view.querySelector('[data-part="pool-dash"]');
  out.order = dash.children.map(c => c.getAttribute('data-part') ?? c.className);
  out.meta = dash.querySelector('[data-part="pool-meta"]').textContent;
  out.warning = dash.querySelector('[data-part="pool-selfcheck-warning"]')?.textContent ?? null;
}
if (signalCount !== undefined) {
  const dash = view.querySelector('[data-part="pool-dash"]');
  const items = dash.querySelector('[data-part="pool-meta"]').children;
  const link = dash.querySelector('[data-part="pool-signal-link"]');
  out.dash = dash.textContent.replace(/\s+/g, ' ');
  out.link = link?.textContent ?? null;
  out.href = link?.querySelector('a')?.getAttribute('href') ?? null;
  out.last = items[items.length - 1].getAttribute('data-part');
  out.lines = view.querySelectorAll('.pool-signals').length;
}
if (scenario === 'drag') {
  // Row 1 (y 17) dragged to the middle of row 3 (y 85): it lands after row 3.
  await drag('11', 17, 88);
  out.posts = posts; out.ids = ids();
}
if (scenario === 'dragUp') {
  await drag('14', 119, 10);
  out.posts = posts; out.ids = ids();
}
if (scenario === 'dragLine') {
  await drag('11', 17, 88, { release: false });
  out.marked = view.querySelectorAll('.pool-q').filter(r => r.className.includes('drop-before') || r.className.includes('drop-after')).map(r => r.getAttribute('data-id') + ':' + (r.className.includes('drop-before') ? 'before' : 'after'));
  out.lifted = row('11').className.includes('drag');
  list().fire('pointerup', { pointerId: 1, clientY: 88 }); await tick();
  out.after = view.querySelectorAll('.pool-q').filter(r => r.className.includes('drop-')).length;
}
if (scenario === 'noMove') {
  await drag('12', 51, 52); // less than a few pixels: a click, not a drag
  await drag('12', 51, 60); // moved, but still inside its own place
  out.posts = posts; out.ids = ids();
}
if (scenario === 'keyDown') { out.prevented = await key('11', 'ArrowDown'); out.posts = posts; out.ids = ids(); out.focus = document.activeElement?.getAttribute('data-id'); }
if (scenario === 'keyUp') { await key('13', 'ArrowUp'); out.posts = posts; out.ids = ids(); }
if (scenario === 'keyHome') { await key('14', 'Home'); out.posts = posts; out.ids = ids(); }
if (scenario === 'keyEdge') { await key('11', 'ArrowUp'); await key('14', 'ArrowDown'); out.posts = posts; out.ids = ids(); }
if (scenario === 'noAlt') { const r = row('11'); r.fire('keydown', { key: 'ArrowDown', altKey: false, target: r }); await tick(); out.posts = posts; }
if (scenario === 'error') {
  failMoves = true;
  await drag('11', 17, 88);
  out.posts = posts; out.ids = ids(); out.toast = toasts.textContent;
  await key('12', 'ArrowDown');
  out.idsAfterKey = ids(); out.toastAfterKey = toasts.textContent;
}
// #858: the state line next to the chip: its sentence, its step and the ⋯; one Resume for every pause.
const top = () => view.querySelector('[data-part="pool-status"]');
const say = () => view.querySelector('[data-part="pool-say"]');
const actions = () => {
  const box = view.querySelector('[data-part="pool-actions"]');
  return box.children.filter(c => c.className !== 'nb-more-wrap').map(c => c.textContent + (c.className === 'bt p' ? ' (blue)' : c.className === 'bt' ? ' (outlined)' : ''));
};
const confirmAsk = async () => { const buttons = askDialog.querySelectorAll('button'); buttons[buttons.length - 1].click(); await tick(); };
const menuItem = (root, action) => root.querySelector(`[data-action="${action}"]`);
const allText = t => view.querySelectorAll('button').concat(view.querySelectorAll('a')).filter(b => b.textContent === t).length;
if (scenario.startsWith('resume') || ['pauseNow', 'pausing', 'running', 'empty', 'dash', 'dashOk'].includes(scenario)) {
  out.state = say().getAttribute('data-state');
  out.say = say().textContent;
  out.actions = actions();
  out.blue = top().querySelectorAll('.bt').filter(b => b.className.split(' ').includes('p')).length;
  out.menu = (view.querySelector('[data-part="pool-head-menu"]')?.querySelectorAll('[role="menuitem"]') ?? []).map(b => b.querySelector('.nb-mi-label').textContent);
  out.resumes = view.querySelectorAll('button').filter(b => b.textContent === 'Resume' || b.textContent === 'Resume now').length;
  out.signIns = allText('Sign in') + allText('Sign in with another account') + allText('Sign in again');
  out.pickTasks = allText('Pick tasks');
  const resume = menuItem(top(), 'resume');
  if (resume) { resume.click(); await tick(); }
  out.calls = calls;
  out.toast = toasts.textContent;
}
if (scenario === 'running') {
  menuItem(top(), 'pause').click(); await tick();
  menuItem(top(), 'more').click();
  menuItem(view.querySelector('[data-part="pool-head-menu"]'), 'pause-now').click(); await tick();
  out.asked = askDialog.open === true;
  await confirmAsk();
  out.calls = calls;
}
if (scenario === 'slotStop') {
  const slot = view.querySelector('.pool-slot[data-id="11"]');
  out.items = slot.querySelectorAll('[role="menuitem"]').map(b => b.querySelector('.nb-mi-label').textContent);
  menuItem(slot, 'more').click();
  menuItem(slot, 'stop').click(); await tick();
  out.asked = askDialog.open === true;
  out.callsBefore = [...calls];
  await confirmAsk();
  out.calls = calls;
  out.toast = toasts.textContent;
}
if (scenario === 'remove') {
  const r = row('12');
  out.items = r.querySelectorAll('[role="menuitem"]').map(b => b.querySelector('.nb-mi-label').textContent);
  menuItem(r, 'more').click();
  menuItem(r, 'remove').click(); await tick();
  out.idsAfterRemove = ids();
  const undo = toasts.querySelector('[data-action="undo"]');
  out.undo = !!undo;
  undo.click(); await tick();
  out.calls = calls; out.posts = posts; out.ids = ids();
}
if (scenario === 'top') {
  menuItem(row('13'), 'top').click(); await tick();
  out.posts = posts; out.ids = ids();
  out.firstItems = row('13').querySelectorAll('[role="menuitem"]').map(b => b.querySelector('.nb-mi-label').textContent);
}
if (scenario === 'signals') {
  const mark = el => { const m = el.querySelector('[data-part="pool-task-warn"]'); return m ? { text: m.textContent, title: m.getAttribute('title'), tag: m.tagName } : null; };
  out.slot = mark(view.querySelector('.pool-slot[data-id="11"]'));
  out.queue = mark(row('12'));
  out.none = mark(row('13'));
  // A click lists the signals under the mark, a second click closes them.
  const slotEl = view.querySelector('.pool-slot[data-id="11"]');
  const listOf = () => slotEl.querySelector('[data-part="pool-task-warn-list"]');
  out.listHidden = listOf().getAttribute('hidden') !== null;
  slotEl.querySelector('[data-part="pool-task-warn"]').click();
  out.listOpen = listOf().getAttribute('hidden') === null;
  out.listItems = listOf().querySelectorAll('li').map(li => li.textContent);
  slotEl.querySelector('[data-part="pool-task-warn"]').click();
  out.listClosed = listOf().getAttribute('hidden') !== null;
  out.list = view.querySelectorAll('[data-part="pool-task-signals"]').length + view.querySelectorAll('.pool-signals').length;
  const other = view.querySelector('[data-part="pool-signals-other"]');
  out.other = other ? other.textContent : null;
  other.querySelector('[data-action="signal-events"]').click(); await tick();
  out.filter = view.querySelector('[data-part="pool-ev-filter"]')?.textContent ?? null;
  out.events = view.querySelectorAll('.pool-ev').map(e => e.querySelector('b').textContent);
}
if (scenario === 'needsAnswer') {
  const a = row('12').querySelector('[data-part="pool-q-action"]');
  out.answer = a ? `${a.textContent} -> ${a.getAttribute('href')}` : null;
}
console.log(JSON.stringify(out));
stop();
process.exit(0);