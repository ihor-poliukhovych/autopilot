// Runs the real Pool page (pool.js) for one project, switches to another and checks that nothing of the first stays. (#624)
// Usage: node pool-switch-harness.mjs <scenario> <js folder>. Prints one JSON object.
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

const settings = key => ({ concurrency: key === 'alpha' ? 3 : 1, maxConcurrency: 4, overlap: 'off', serialPaths: [], unattended: false, masterEnabled: false, maxAgentRuns: key === 'alpha' ? 77 : 0,
  stopAtUsagePercent: key === 'alpha' ? 91 : 80, integrationEnabled: true, selfCheckMinutes: 20, alwaysAsk: ['secrets'], defaults: {} });
const alphaStatus = () => ({
  status: 'Idle', subStatus: '', busy: false, pause: { reason: 'Alpha usage limit', retryAt: null, accountProblem: false }, queue: [{ id: '501', title: 'Alpha queued task', readiness: 'ready' }],
  slots: [{ id: '502', title: 'Alpha running task', state: 'running', stage: 'implement', attempt: 1, since: new Date().toISOString() }], parked: [], settings: settings('alpha'),
  integration: { enabled: true, baseBranch: 'main', branch: 'integration/alpha', finalPrUrl: 'https://example.test/pr/1', merges: [{ workItemId: '1', taskBranch: 'a', mergedAt: new Date().toISOString() }] },
  agentRunsToday: 145, waitCounts: { slot: 1, you: 0, other: 0, pool: 0 }, progress: { done: 145, total: 153, inRun: 8 },
  timeline: [{ time: new Date().toISOString(), event: 'TaskMerged', taskId: '501', detail: 'Alpha merged #501' }], estimate: null,
});
const betaStatus = () => ({
  status: 'Idle', subStatus: '', busy: false, pause: null, queue: [], slots: [], parked: [], settings: settings('beta'),
  integration: { enabled: true, baseBranch: 'main', branch: null, merges: [] }, agentRunsToday: 0, waitCounts: { slot: 0, you: 0, other: 0, pool: 0 }, progress: { done: 0, total: 0, inRun: 0 }, timeline: [], estimate: null,
});
const server = { reads: { alpha: 0, beta: 0 }, hold: null };
const json = body => ({ ok: true, status: 200, headers: { get: () => null }, text: async () => JSON.stringify(body) });
const answer = (key, path) => {
  const a = key === 'alpha';
  if (path.endsWith('/pool/status')) return a ? alphaStatus() : betaStatus();
  if (path.endsWith('/pool/tasks')) return { counts: null };
  if (path.endsWith('/pool/models')) return { model: '', effort: '', knownModels: [], efforts: [], roles: [], problems: [] };
  if (path.endsWith('/autopilot-mode')) return { enabled: false, stayHuman: [] };
  if (path.endsWith('/schedule')) return { set: false };
  if (path.endsWith('/pool')) return a ? [{ id: '501', title: 'Alpha queued task', position: 1 }] : [];
  return {};
};
globalThis.fetch = async (url, options = {}) => {
  const path = String(url).split('?')[0];
  const key = /\/projects\/([^/]+)\//.exec(path)?.[1];
  if (options.method === 'GET' && key) {
    server.reads[key]++;
    if (server.hold && key === server.hold.key && path.endsWith('/pool/status')) await server.hold.gate;
    if (server.insights && path.endsWith('/insights')) {
      await server.insights.gate;
      if (server.insights.fail) return { ok: false, status: 500, headers: { get: () => null }, text: async () => 'boom' };
    }
  }
  return json(answer(key, path));
};

const [, , scenario, jsDir] = process.argv;
const { pathToFileURL } = await import('node:url');
const { join } = await import('node:path');
const load = f => import(pathToFileURL(join(jsDir, f)).href);
const { installScopeGuard } = await load('projectscope.js');
const poolPage = await load('pool.js');
const tick = async () => { for (let i = 0; i < 10; i++) await new Promise(r => setImmediate(r)); };
const text = el => el.textContent.replace(/\s+/g, ' ');

// The router of app.js in miniature: a generation, the previous page's cleanup, the scope guard, then the page.
let generation = 0;
let cleanup = null;
const guard = installScopeGuard(globalThis, () => generation);
const intervals = [];
const realSet = globalThis.setInterval;
globalThis.setInterval = (fn, ms) => { const t = realSet(fn, 5); t.ms = ms; intervals.push(t); return t; };
async function show(key) {
  const mine = ++generation;
  if (cleanup) { try { cleanup(); } catch { /* ignore */ } cleanup = null; }
  guard.enter(key);
  const view = new FakeElement('div');
  const stop = await poolPage.render({ view, key, rest: [] });
  if (mine !== generation) { stop?.(); return { view, stale: true }; }
  cleanup = stop;
  document.body.replaceChildren(view);
  return { view, stale: false };
}
const part = (view, name) => view.querySelector(`[data-part="${name}"]`);
const leaks = page => ['145', 'Alpha', 'integration/alpha', '501', '502', '91', '77'].filter(w => text(page).includes(w));

if (scenario === 'switch') {
  const a = await show('alpha');
  const alpha = { text: text(a.view), queue: part(a.view, 'pool-queue') !== null, hasDone: text(a.view).includes('145 done') };
  const b = await show('beta');
  const nothing = part(b.view, 'pool-nothing');
  console.log(JSON.stringify({
    alpha, leaks: leaks(b.view), nothing: nothing && !nothing.hidden, nothingText: nothing ? text(nothing) : '',
    tilesHidden: part(b.view, 'pool-dash').hidden, progressHidden: part(b.view, 'pool-dash').hidden, slotsHidden: part(b.view, 'pool-slots').hidden,
    queue: text(part(b.view, 'pool-queue')), events: text(part(b.view, 'pool-events')), facts: text(part(b.view, 'pool-facts')),
    pauseBanner: !!b.view.querySelector('.pool-pause'), dialogs: document.body.querySelectorAll('dialog').length, showsAlpha: text(document.body).includes('Alpha'),
  }));
  cleanup();
}

if (scenario === 'late') {
  // The page of alpha is still waiting for its status when the person switches to beta; the answer then arrives.
  let open; server.hold = { key: 'alpha', gate: new Promise(r => { open = r; }) };
  const late = show('alpha');
  await tick();
  const b = await show('beta');
  open();
  const a = await Promise.race([late, tick().then(() => ({ pending: true }))]);
  await tick();
  console.log(JSON.stringify({ alphaSettled: !a.pending, leaks: leaks(b.view), page: leaks(document.body), nothing: !part(b.view, 'pool-nothing').hidden }));
  cleanup();
}

if (scenario === 'timers') {
  // After the switch only beta is read again on the timer; alpha's timer is gone.
  await show('alpha');
  await show('beta');
  const before = { ...server.reads };
  await new Promise(r => setTimeout(r, 120));
  const alphaTimers = intervals.length;
  console.log(JSON.stringify({ alphaReads: server.reads.alpha - before.alpha, betaReads: server.reads.beta - before.beta, timers: alphaTimers }));
  cleanup();
}

if (scenario === 'dialogs') {
  // A dialog of alpha (the settings dialog) is closed by the switch and nothing of it stays on the page.
  const a = await show('alpha');
  part(a.view, 'pool-change').click();
  await tick();
  const open = document.body.querySelectorAll('dialog').length;
  const b = await show('beta');
  console.log(JSON.stringify({ open, after: document.body.querySelectorAll('dialog').length, leaks: leaks(b.view) }));
  cleanup();
}

if (scenario === 'guard') {
  // The scope guard on its own: a stale read of the old project is dropped, a same-project read and a write pass.
  let gen = 0; const gates = [];
  const target = { fetch: (url, o) => new Promise((resolve, reject) => { gates.push({ url, resolve: () => resolve('ok:' + url), reject, o }); o?.signal?.addEventListener('abort', () => reject(Object.assign(new Error('aborted'), { name: 'AbortError' }))); }) };
  const g = installScopeGuard(target, () => gen);
  g.enter('a');
  const settled = {};
  const watch = (name, p) => p.then(v => { settled[name] = v; }, e => { settled[name] = 'error:' + e.name; });
  watch('oldRead', target.fetch('/api/projects/a/pool/status', { method: 'GET' }));
  watch('write', target.fetch('/api/projects/a/pool/pause', { method: 'POST' }));
  watch('counts', target.fetch('/api/projects/b/counts', { method: 'GET' }));
  gen++; g.enter('b');
  watch('newRead', target.fetch('/api/projects/b/pool/status', { method: 'GET' }));
  for (const x of gates) { if (!x.o?.signal?.aborted) x.resolve(); }
  await tick();
  console.log(JSON.stringify({ settled, oldAborted: gates[0].o.signal.aborted }));
}

if (scenario === 'insights-slow' || scenario === 'insights-left' || scenario === 'insights-fail') {
  // Task 1333: the page is drawn from the pool, status and tasks; the slow insights are added after the pool-cols block.
  const errors = [];
  process.on('unhandledRejection', e => errors.push(String(e)));
  let open; server.insights = { gate: new Promise(r => { open = r; }), fail: scenario === 'insights-fail' };
  const a = await show('alpha');
  const panels = () => a.view.querySelectorAll('[data-part="pool-insights"]').length;
  const before = { queue: text(part(a.view, 'pool-queue')).includes('Alpha queued task'), slots: text(part(a.view, 'pool-slots')).includes('Alpha running task'), panels: panels() };
  if (scenario === 'insights-left') cleanup();
  open();
  await tick();
  const panel = part(a.view, 'pool-insights');
  const kids = panel ? panel.parentNode.children : [];
  const cols = a.view.querySelector('.pool-cols');
  console.log(JSON.stringify({ before, after: { panels: panels(), directlyAfterCols: !!panel && !!cols && kids.indexOf(panel) === kids.indexOf(cols) + 1 && kids.at(-1) === panel }, errors }));
  if (scenario !== 'insights-left') cleanup();
}

if (scenario === 'header') {
  // Task 1257: the branch is a row of Settings in effect, plain text (no code box) with its merged tasks and the final PR as a plain link.
  const a = await show('alpha');
  const dd = part(a.view, 'pool-integration-branch');
  const pr = a.view.querySelector('.pool-final-pr');
  console.log(JSON.stringify({ tag: dd.tagName, text: text(dd), code: dd.querySelectorAll('code').length, meta: !!part(a.view, 'pool-meta'), pr: pr ? { tag: pr.tagName, text: text(pr) } : null, raw: /\]\(|<a |\*\*/.test(text(dd)) }));
  cleanup();
}
