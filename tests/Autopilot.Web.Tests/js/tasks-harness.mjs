// Runs the real wwwroot/js/tasks.js (with a fake api.js and a tiny fake DOM). Usage: node tasks-harness.mjs <scenario> <dir>
// Prints one JSON object (the requests the page made) on stdout; TasksPageRequestTests asserts on it.

class FakeNode {
  constructor() { this.parentNode = null; }
  remove() { if (this.parentNode) this.parentNode.children = this.parentNode.children.filter(c => c !== this); this.parentNode = null; }
}
class FakeText extends FakeNode {
  constructor(text) { super(); this.text = String(text); }
  get textContent() { return this.text; }
}
class FakeElement extends FakeNode {
  constructor(tag) {
    super();
    this.tagName = tag; this.children = []; this.attrs = {}; this.listeners = {}; this.style = { cssText: '' };
    this.className = ''; this.value = ''; this.dataset = {};
    const self = this;
    this.classList = {
      add: c => { if (!self.hasClass(c)) self.className = (self.className + ' ' + c).trim(); },
      remove: c => { self.className = self.className.split(/\s+/).filter(x => x && x !== c).join(' '); },
      toggle: (c, on) => { if (on) self.classList.add(c); else self.classList.remove(c); },
    };
  }
  hasClass(c) { return this.className.split(/\s+/).includes(c); }
  get textContent() { return this.children.map(c => c.textContent).join(''); }
  set textContent(v) { this.replaceChildren(); if (v !== '') this.append(String(v)); }
  setAttribute(k, v) { this.attrs[k] = String(v); if (k === 'class') this.className = String(v); if (k.startsWith('data-')) this.dataset[k.slice(5)] = String(v); }
  getAttribute(k) { return this.attrs[k] ?? null; }
  removeAttribute(k) { delete this.attrs[k]; }
  addEventListener(type, fn) { (this.listeners[type] ??= []).push(fn); }
  focus() { globalThis.__focused = this; }
  append(...items) {
    for (const item of items) {
      if (item instanceof FakeFragment) { const moved = [...item.children]; item.children = []; for (const m of moved) this.append(m); continue; }
      const node = item instanceof FakeNode ? item : new FakeText(item);
      node.remove(); node.parentNode = this; this.children.push(node);
    }
  }
  replaceChildren(...items) { for (const c of this.children) c.parentNode = null; this.children = []; if (items.length) this.append(...items); }
  after(node) { const p = this.parentNode; p.children.splice(p.children.indexOf(this) + 1, 0, node); node.parentNode = p; }
  get isConnected() { return true; }
  matches(sel) { return sel.split('.').filter(Boolean).every(c => this.hasClass(c)); }
  closest(sel) { for (let n = this; n; n = n.parentNode) if (n.matches?.(sel)) return n; return null; }
  querySelectorAll(sel, out = []) { for (const c of this.children) if (c instanceof FakeElement) { if (c.matches(sel)) out.push(c); c.querySelectorAll(sel, out); } return out; }
  querySelector(sel) { return this.querySelectorAll(sel)[0] ?? null; }
  fire(type, extra = {}) {
    const ev = { type, target: this, currentTarget: this, defaultPrevented: false, preventDefault() { this.defaultPrevented = true; }, stopPropagation() {}, ...extra };
    for (const fn of this.listeners[type] ?? []) fn(ev);
    return ev;
  }
}
class FakeFragment extends FakeElement { constructor() { super('#fragment'); } }

globalThis.Node = FakeNode;
const liveSlot = new FakeElement('div'); // the header slot of the live indicator (task 654)
globalThis.document = {
  createElement: t => new FakeElement(t),
  createElementNS: (_ns, t) => new FakeElement(t),
  createDocumentFragment: () => new FakeFragment(),
  createTextNode: t => new FakeText(t),
  getElementById: id => (id === 'header-live' ? liveSlot : new FakeElement('div')),
  activeElement: null,
};
globalThis.localStorage = { getItem: () => null, setItem() {} };

// Fake timers: every setInterval is recorded so the scenario can tick it and see whether it is still running.
const intervals = [];
globalThis.setInterval = (fn, ms) => { const t = { fn, ms, live: true }; intervals.push(t); return t; };
globalThis.clearInterval = t => { if (t) t.live = false; };
const realSetTimeout = globalThis.setTimeout;
globalThis.setTimeout = (fn, ms) => realSetTimeout(fn, Math.min(ms, 1));

const [, , scenario, dir] = process.argv;
const tasks = await import(new URL('tasks.js', 'file:///' + dir.replace(/\\/g, '/') + '/').href);

const calls = [];
const sent = [];
const state = { busy: false, triage: {} };
const item = id => ({ id, title: `Task ${id}`, triage: null, lastRun: null, inPool: false });
// The 'look-*' scenarios (#572) use a richer project: a group with two tasks, two loose tasks and a closed one.
const at = '2026-11-29T12:48:00Z';
const richItems = [
  { ...item(1), title: 'Feedback form', triage: { label: 'needs-human', stale: false, triagedAt: at }, labels: ['P1', 'ui'] },
  { ...item(2), title: 'Tracker adapter', triage: { label: 'agent-ready', stale: false, triagedAt: at }, labels: ['ui', 'depends-on:1'] },
  { ...item(3), title: 'Pool page', labels: [] },
  { ...item(4), title: 'Gate limits', triage: { label: 'agent-ready', stale: true, triagedAt: at }, labels: ['P2'], inPool: true, poolPosition: 1 },
];
const richTree = [
  { id: 10, title: 'Feedback loop', status: 'in progress', counts: { done: 0, inProgress: 2, needsYou: 0, notStarted: 0, ready: 0, open: 2 }, children: [
    { id: 1, title: 'Feedback form', status: 'needs you', children: [] },
    { id: 2, title: 'Tracker adapter', status: 'in progress', dependsOn: ['1'], children: [] }] },
  { id: 3, title: 'Pool page', status: 'not started', children: [] },
  { id: 4, title: 'Gate limits', status: 'not started', children: [] },
  { id: 5, title: 'Old work', status: 'done', closed: true, children: [] },
];
globalThis.__api = {
  get: async path => {
    calls.push('GET ' + path.replace('/projects/k', ''));
    if (state.plan && path.includes('/pool/group/10/link-plan/')) return state.plan;
    if (path.endsWith('/pool/group/10/summary')) {
      return { groupId: 10, title: 'Feedback loop', taskCount: 2, openCount: 2, doneCount: 0, toAddCount: 2, estimatedAgentRuns: 4,
        integrationBranch: 'integration/20261201-group-10', message: null,
        settings: { concurrency: 3, retries: 1, overlap: 'off', unattended: false, model: null, effort: null, maxAgentRuns: null, stopAtUsagePercent: 80, integrationEnabled: true, baseBranch: 'main' } };
    }
    if (state.jobs && path.includes('/jobs/')) return state.jobs(path);
    if (state.rich && path.endsWith('/tasks/tree')) return richTree;
    if (state.rich && (path.includes('/tasks?') || path.endsWith('/tasks'))) {
      return { page: 1, pageSize: 200, total: 4, items: richItems, counts: { all: 4, needsHuman: 1, agentReady: 2, notTriaged: 1, stale: 1 },
        status: { busy: false, owner: 'x' }, triageJobs: {}, activeJobs: {}, localTasks: true, legacyTaskFiles: false, cards: {} };
    }
    if (state.rich && path.endsWith('/tasks/2')) {
      return { task: { id: '2', number: 2, title: 'Tracker adapter', body: state.body ?? 'Split of 178, part 3.', labels: ['P1', 'ui', 'depends-on:1'], state: 'open', closed: false,
        author: 'ipoli', createdAt: '2026-11-28T12:18:00Z', updatedAt: at, parentNumber: 10 },
        triage: { label: 'needs-human', risk: 'high', reason: 'Which tool first?', stale: false, triagedAt: at, acceptanceCriteria: state.criteria }, triageJob: null, acceptanceResults: state.results, acceptanceRun: state.run,
        comments: [{ author: 'ipoli', body: 'Split first.', createdAt: at }], history: [{ summary: 'Task created.', createdAt: at }] };
    }
    if (state.closed && path.endsWith('/tasks/tree')) return [{ id: 1, title: 'Task 1', status: 'done', closed: true, children: [] }, { id: 2, title: 'Task 2', status: 'done', closed: true, children: [] }];
    if (state.empty && path.endsWith('/tasks/tree')) return [];
    if (state.empty && (path.includes('/tasks?') || path.endsWith('/tasks'))) {
      return { page: 1, pageSize: 200, total: 0, items: [], counts: { all: 0, needsHuman: 0, agentReady: 0, notTriaged: 0, stale: 0 },
        status: { busy: false, owner: 'x' }, triageJobs: {}, activeJobs: {}, localTasks: true, legacyTaskFiles: false, cards: {} };
    }
    if (path.endsWith('/tasks/tree')) return [{ id: 1, title: 'Task 1', status: 'not started', children: [] }, { id: 2, title: 'Task 2', status: 'not started', children: [] }];
    if (path.includes('/tasks?') || path.endsWith('/tasks')) {
      return { page: 1, pageSize: 200, total: 2, items: [item(1), item(2)], counts: { all: 2, needsHuman: 0, agentReady: 0, notTriaged: 2, stale: 0 },
        status: { busy: state.busy, owner: 'x' }, triageJobs: state.triage, activeJobs: {}, localTasks: true, legacyTaskFiles: false,
        // Task 1 went through the pipeline, task 2 did not.
        cards: { 1: { dots: [], stages: [], detail: { meta: [], result: '-', note: '-' }, outsideAutopilot: false }, 2: { dots: [], stages: [], detail: { meta: [], result: '-', note: '-' }, outsideAutopilot: true } } };
    }
    if (path.endsWith('/tasks/9/card')) return { item: { id: 9, title: 'Task nine', lastRun: null }, card: { dots: [], stages: [], detail: { meta: [], result: '-', note: '-' }, outsideAutopilot: false } };
    const m = /\/tasks\/(\d+)$/.exec(path);
    if (m) return { task: { id: Number(m[1]), number: Number(m[1]), title: `Task ${m[1]}`, body: '', labels: [], state: 'open', closed: false, author: 'me', createdAt: null }, triage: null, triageJob: null, comments: [], history: [] };
    throw new Error('unexpected ' + path);
  },
  post: async (path, b) => { calls.push('POST ' + path.replace('/projects/k', '')); sent.push({ path, body: b }); return state.post ? state.post(path, b) : {}; },
  put: async (path, b) => { calls.push('PUT ' + path.replace('/projects/k', '')); sent.push({ path, body: b }); return {}; },
};

const lists = () => calls.filter(c => c.startsWith('GET /tasks?') || c === 'GET /tasks').length;
const trees = () => calls.filter(c => c === 'GET /tasks/tree').length;
const settle = () => new Promise(r => realSetTimeout(r, 20));
const mount = async rest => {
  const view = new FakeElement('div');
  const stop = await tasks.render({ view, key: 'k', rest, project: {}, state: {}, go() {}, refreshState() {} });
  await settle();
  return { view, stop };
};
const buttonText = (view, text) => view.querySelectorAll('.tb-btn').find(b => b.textContent === text);
const tags = (el, tag) => walk(el).filter(e => e.tagName === tag);
const walk = (el, out = []) => { for (const c of el.children || []) if (c instanceof FakeElement) { out.push(c); walk(c, out); } return out; };
const ids = view => view.querySelectorAll('.tt-item').map(r => r.dataset.id);
const tick = (chip, value) => { const box = walk(chip).find(e => e.tagName === 'input' && e.value === value); box.checked = true; box.fire('change'); };

let result;
switch (scenario) {
  case 'visit': {
    const { view, stop } = await mount([]);
    const afterOpen = { calls: [...calls], lists: lists(), trees: trees() };
    const rows = view.querySelectorAll('.tt-item');
    rows[1].fire('click'); await settle();             // select another task: the detail loads, the list does not
    const afterSelect = { lists: lists(), trees: trees() };
    liveSlot.querySelectorAll('.refresh')[0].fire('click'); await settle();
    const afterRefresh = { lists: lists(), trees: trees() };
    stop();
    result = { afterOpen, afterSelect, afterRefresh, timers: intervals.length };
    break;
  }
  case 'deeplink': {
    await mount(['2']);
    result = { calls: [...calls], lists: lists(), trees: trees() };
    break;
  }
  case 'poll': {
    state.busy = true;
    const { stop } = await mount([]);
    const live = intervals.filter(t => t.live);
    const before = { lists: lists(), trees: trees() };
    live[0].fn(); await settle();
    const afterTick = { lists: lists(), trees: trees() };
    state.busy = false;                                 // the run ended: the next tick is the last one
    live[0].fn(); await settle();
    const liveAfterEnd = intervals.filter(t => t.live).length;
    stop();
    result = { timers: intervals.length, ms: live[0].ms, before, afterTick, liveAfterEnd, liveAfterStop: intervals.filter(t => t.live).length };
    break;
  }
  case 'triage-poll': {
    state.triage = { 1: { isActive: true, status: 'running' } };
    const { stop } = await mount([]);
    const live = intervals.filter(t => t.live).length;
    stop();
    result = { live, liveAfterStop: intervals.filter(t => t.live).length };
    break;
  }
  case 'idle': {
    const { stop } = await mount([]);
    result = { timers: intervals.length };
    stop();
    break;
  }
  case 'panel': {
    // The detail is the shared panel (D-036): opened from Tasks it shows the Task tab first.
    const { view, stop } = await mount(['2']);
    const tabsOf = () => view.querySelectorAll('.ptab').map(b => b.getAttribute('data-tab'));
    const selected = view.querySelectorAll('.ptab').find(b => b.getAttribute('aria-selected') === 'true')?.getAttribute('data-tab');
    const hasEdit = view.querySelectorAll('.pdetail-head').some(c => walk(c).some(e => e.getAttribute('data-action') === 'edit-task' && e.textContent === '✎'));
    const panels = view.querySelectorAll('.pdetail').length;
    const tabs = tabsOf();
    view.querySelectorAll('.tt-item')[0].fire('click'); await settle();
    const pipelineTabs = tabsOf().filter(t => t === 'progress');
    stop();
    result = { tabs, selected, hasEdit, panels, pipelineTabs };
    break;
  }
  case 'table': {
    // Task 436: the page opens on the whole table; a row opens the shared panel beside it; Close brings the table back.
    const { view, stop } = await mount([]);
    const layout = () => view.querySelectorAll('.tasks-layout')[0];
    const panels = () => view.querySelectorAll('.pdetail').length;
    const open = { detail: layout().hasClass('has-detail'), panels: panels(), rows: view.querySelectorAll('.tt-item').length };
    view.querySelectorAll('.tt-item')[0].fire('click'); await settle();
    const clicked = { detail: layout().hasClass('has-detail'), panels: panels(), selected: view.querySelectorAll('.tt-item').find(r => r.hasClass('selected'))?.dataset.id ?? null };
    // #854: no Close link above the panel; the panel's ✕ closes it.
    const closeLinks = view.querySelectorAll('.tt-close').length;
    walk(view).find(e => e.getAttribute('data-action') === 'close-panel').fire('click'); await settle();
    const closed = { detail: layout().hasClass('has-detail'), panels: panels() };
    stop();
    result = { openDetail: open.detail, openPanels: open.panels, rows: open.rows, clickedDetail: clicked.detail, clickedPanels: clicked.panels,
      selected: clicked.selected, closedDetail: closed.detail, closedPanels: closed.panels, closeLinks, lists: lists() };
    break;
  }
  case 'phone': {
    // Up to 900px an open task is its own history entry; "All tasks" and the back button show the list as it was left.
    globalThis.matchMedia = q => ({ matches: q === '(max-width: 900px)' });
    const entries = ['#/p/k/tasks'];
    const win = { hash: '#/p/k/tasks' };
    const handlers = [];
    const scrolls = [];
    globalThis.location = win;
    let list = null; // a hidden list shortens the page, so the browser moves it to the top
    Object.defineProperty(globalThis, 'scrollY', { configurable: true, get: () => (list?.hasClass('has-detail') ? 0 : 500) });
    globalThis.scrollTo = (x, y) => scrolls.push(y);
    globalThis.addEventListener = (t, fn) => { if (t === 'hashchange') handlers.push(fn); };
    globalThis.removeEventListener = (t, fn) => { const i = handlers.indexOf(fn); if (i >= 0) handlers.splice(i, 1); };
    let routed = 0;
    globalThis.history = {
      pushState: (_s, _t, hash) => { entries.push(hash); win.hash = hash; },
      replaceState: (_s, _t, hash) => { entries[entries.length - 1] = hash; win.hash = hash; },
      back: () => { entries.pop(); win.hash = entries[entries.length - 1]; let stopped = false; for (const fn of handlers) fn({ stopImmediatePropagation() { stopped = true; } }); if (!stopped) routed++; },
    };
    state.rich = true;
    const { view, stop } = await mount([]);
    const chip = key => view.querySelectorAll('.dd').find(d => d.getAttribute('data-filter') === key);
    tick(chip('triage'), 'needs-human'); await settle();
    const filtered = ids(view);
    list = view.querySelectorAll('.tasks-layout')[0];
    view.querySelectorAll('.tt-item')[0].fire('click'); await settle();
    const layout = view.querySelectorAll('.tasks-layout')[0];
    const top = view.querySelectorAll('.tasks-top')[0];
    const open = { detail: layout.hasClass('has-detail'), topHidden: top.hasClass('has-detail'), links: view.querySelectorAll('.back-to-list').length, entries: entries.length, hash: win.hash };
    view.querySelectorAll('.back-to-list')[0].fire('click'); await settle();
    const back = { detail: layout.hasClass('has-detail'), ids: ids(view), entries: entries.length, routed, scrolls: [...scrolls] };
    view.querySelectorAll('.tt-item')[0].fire('click'); await settle();
    entries.pop(); win.hash = entries[entries.length - 1];
    for (const fn of handlers) fn({ stopImmediatePropagation() {} }); await settle();     // the browser's back button
    const button = { detail: layout.hasClass('has-detail'), ids: ids(view), scrolls: [...scrolls] };
    // The panel's ✕ leaves no second list entry behind, and a double tap goes back once. Back is asynchronous in a browser.
    const goBack = globalThis.history.back;
    let backs = 0;
    globalThis.history.back = () => { backs++; };
    const first = view.querySelectorAll('.tt-item')[0];
    const openedId = first.dataset.id;
    first.fire('click'); await settle();
    const focusOpen = globalThis.__focused?.hasClass('back-to-list') ?? false;
    const cross = walk(view).find(e => e.getAttribute('data-action') === 'close-panel');
    cross.fire('click'); cross.fire('click');
    goBack(); await settle();
    const closed = { detail: layout.hasClass('has-detail'), entries: entries.length, backs, focusOpen, focusRow: globalThis.__focused?.dataset.id === openedId && globalThis.__focused?.hasClass('tt-item') };
    stop();
    result = { filtered, open, back, button, closed, handlersAfterStop: handlers.length };
    break;
  }
  case 'panel-missing': {
    // Task 9 is not in the loaded page of the list: the panel reads its card on its own.
    const { view, stop } = await mount(['9']);
    const tabs = view.querySelectorAll('.ptab').map(b => b.getAttribute('data-tab'));
    const title = view.querySelectorAll('.pdetail-title')[0]?.textContent;
    stop();
    result = { tabs, title, calls: [...calls], lists: lists() };
    break;
  }
  case 'look-filters': {
    // #572: the chips filter the loaded list in the page; no filter sends a request.
    state.rich = true;
    const { view, stop } = await mount([]);
    const chip = key => view.querySelectorAll('.dd').find(d => d.getAttribute('data-filter') === key);
    const chips = view.querySelectorAll('.dd').map(d => d.getAttribute('data-filter'));
    const all = ids(view);
    const listsBefore = lists();
    tick(chip('triage'), 'needs-human'); await settle();
    const needsPerson = ids(view);
    const set = view.querySelectorAll('.dd-btn').filter(b => b.hasClass('set')).length;
    const shown = view.querySelectorAll('.tb-shown')[0]?.textContent;
    view.querySelectorAll('.tb-clear')[0].fire('click'); await settle();
    const cleared = ids(view);
    tick(chip('label'), 'P2'); await settle();
    const p2 = ids(view);
    view.querySelectorAll('.tb-clear')[0].fire('click'); await settle();
    view.querySelectorAll('.tb-view')[0].fire('click'); await settle();
    const flat = ids(view);
    view.querySelectorAll('.tb-view')[0].fire('click'); await settle();
    const search = view.querySelectorAll('.tb-search')[0];
    search.value = 'gate'; search.fire('input'); await settle();
    const searched = ids(view);
    search.value = ''; search.fire('input'); await settle();
    view.querySelectorAll('.tb-stat').find(b => b.textContent.startsWith('Ready')).fire('click'); await settle();
    const statPick = ids(view);
    view.querySelectorAll('.tb-clear')[0].fire('click'); await settle();
    tick(chip('state'), 'closed'); await settle();
    const withClosed = ids(view);
    const live = liveSlot.querySelectorAll('.live').length;
    const refreshButtons = view.querySelectorAll('.tb-btn').filter(b => b.textContent === 'Refresh').length;
    stop();
    result = { chips, all, withClosed, needsPerson, set, shown, cleared, p2, flat, searched, statPick, live, refreshButtons, listsBefore, listsAfter: lists() };
    break;
  }
  case 'all-closed': {
    // Task 932: every task closed and the default filter shows a friendly card; its button lists the closed tasks.
    state.closed = true;
    const { view, stop } = await mount([]);
    const text = () => view.querySelectorAll('.empty').map(e => e.textContent).join('|');
    const showBtns = () => walk(view).filter(e => e.getAttribute('data-action') === 'show-closed');
    const open = { text: text(), button: showBtns().map(b => b.textContent), rows: ids(view) };
    const listsBefore = lists();
    showBtns()[0].fire('click'); await settle();
    const after = { text: text(), rows: ids(view), shown: view.querySelectorAll('.tb-shown')[0]?.textContent,
      state: view.querySelectorAll('.dd-btn').filter(b => b.hasClass('set')).map(b => b.textContent), clearHidden: view.querySelectorAll('.tb-clear')[0].hidden };
    view.querySelectorAll('.tb-clear')[0].fire('click'); await settle();
    const cleared = text();
    // A changed filter that matches nothing keeps the old message.
    const search = view.querySelectorAll('.tb-search')[0];
    search.value = 'zzz'; search.fire('input'); await settle();
    const searched = text();
    stop();
    result = { open, after, cleared, searched, listsBefore, listsAfter: lists() };
    break;
  }
  case 'open-only': {
    const { view, stop } = await mount([]);
    const text = view.querySelectorAll('.empty').map(e => e.textContent).join('|');
    stop();
    result = { text, rows: ids(view) };
    break;
  }
  case 'look-tasktab': {
    // #572: the Task tab reads like the design: actions, facts, body, comments; the edit form opens from Edit.
    state.rich = true;
    const { view, stop } = await mount(['2']);
    const facts = view.querySelectorAll('.tfacts')[0];
    const dts = walk(facts).filter(e => e.tagName === 'dt').map(e => e.textContent);
    const dds = walk(facts).filter(e => e.tagName === 'dd').map(e => e.textContent);
    const actions = view.querySelectorAll('.pdetail-head')[0];
    const headButtons = walk(actions).filter(e => e.tagName === 'button');
    const buttons = headButtons.map(b => b.getAttribute('title'));
    const headText = headButtons.map(b => b.textContent);
    const taskTabEdits = walk(view.querySelectorAll('.task-tab')[0]).filter(e => e.getAttribute('data-action') === 'edit-task').length;
    const body = view.querySelectorAll('.task-body')[0]?.textContent;
    const comments = view.querySelectorAll('.task-sec').map(e => e.textContent);
    const formBefore = view.querySelectorAll('.task-edit').length;
    // #854: Add comment is outlined and only enabled once there is text.
    const isHidden = e => e.hidden !== undefined ? !!e.hidden : e.getAttribute('hidden') !== null;
    const add = walk(view).find(e => e.getAttribute('data-action') === 'add-comment');
    const area = walk(view).find(e => e.getAttribute('aria-label') === 'Comment');
    const addBefore = !!add.disabled;
    area.value = 'Looks good'; area.fire('input');
    const comment = { before: addBefore, after: !!add.disabled, cls: add.className };
    walk(actions).find(e => e.getAttribute('data-action') === 'edit-task').fire('click'); await settle();
    const form = view.querySelectorAll('.task-edit')[0];
    const formText = form ? form.textContent : '';
    // #854: Save changes shows, blue, only once a field differs from the task.
    const saveEl = walk(form).find(e => e.getAttribute('data-action') === 'save-task');
    const saveBefore = isHidden(saveEl);
    const titleInput = walk(form).find(e => e.tagName === 'input');
    titleInput.value = titleInput.value + ' (changed)'; form.fire('input');
    const save = { before: saveBefore, after: isHidden(saveEl), cls: saveEl.className };
    stop();
    result = { dts, dds, buttons, headText, taskTabEdits, body, comments, formBefore, formText, comment, save };
    break;
  }
  case 'at-page': {
    // #601: the AT show as their own list under the story, the triage criteria in another list marked "from triage".
    state.rich = true;
    state.body = 'As a user I want X.\n\n## Acceptance tests\n\n- given a, when b, then c\n- given d, when e, then f\n';
    state.criteria = ['It builds', 'It has tests'];
    const { view, stop } = await mount(['2']);
    const part = p => walk(view).filter(e => e.getAttribute('data-part') === p);
    const rows = p => part(p).flatMap(l => walk(l).filter(e => e.hasClass('at-row')).map(r => r.textContent));
    result = { story: part('task-body')[0]?.textContent, at: rows('at-list').filter(t => !t.includes('from triage')), triage: rows('triage-criteria'),
      empty: part('at-empty').length, tags: walk(view).filter(e => e.hasClass('at-tag')).map(e => e.textContent),
      block: part('at-block').map(e => e.textContent).join(' '),
      badges: part('at-block').flatMap(b => walk(b).filter(e => e.hasClass('badge') || e.hasClass('chip') || e.hasClass('at-status'))).length };
    stop();
    break;
  }
  case 'desc-parts': {
    // The description in parts: an opened row stays open when the tab reads the task again, and the comments stay last.
    state.rich = true;
    state.body = 'Intro.\n\n## Acceptance tests\n\n- one\n- two\n- three\n- four\n- five\n\n## Build\n\n- a\n- b\n\n## Mockup\n\n![m](attachment:' + 'a'.repeat(32) + '.png)\n\n## Limits\n\nText.\n';
    state.criteria = ['It builds'];
    state.results = [{ text: 'two', status: 'failed', detail: 'T.Two' }, { text: 'one', status: 'passed', detail: 'T.One' },
      { text: 'three', status: 'manual', detail: 'Look at it.' }, { text: 'four', status: 'not-covered' }, { text: 'five, as it was before', status: 'passed', detail: 'T.Five' }];
    const { view, stop } = await mount(['2']);
    const tab = view.querySelectorAll('.task-tab')[0];
    const part = p => walk(tab).filter(e => e.getAttribute('data-part') === p);
    const heads = () => view.querySelectorAll('.desc-fold-head');
    const rows = () => heads().map((b, i) => `${b.textContent} ${b.getAttribute('aria-expanded')} ${part('desc-fold-body')[i].getAttribute('hidden') ?? 'shown'}`);
    const order = () => tab.children.map(c => c.getAttribute('data-part') ?? c.className);
    const first = { rows: rows(), order: order(), body: part('task-body')[0]?.textContent };
    heads()[1].fire('click');
    const old = heads()[1];
    const reads = calls.filter(c => c === 'GET /tasks/2').length;
    const refreshed = tab.refresh(); await settle();
    const after = { refreshed, rows: rows(), order: order(), redrawn: heads()[1] !== old, reads: calls.filter(c => c === 'GET /tasks/2').length - reads };
    result = { first, after, summary: part('at-summary')[0]?.textContent, tests: view.querySelectorAll('.at-row').slice(0, 5).map(r => r.textContent),
      reasons: part('at-list')[0].children.map(r => r.children[2].getAttribute('title')) };
    stop();
    break;
  }
  case 'at-run': {
    // The time of the run is shown in the time zone of the person: here another day than in UTC.
    process.env.TZ = 'Asia/Tokyo';
    state.rich = true;
    state.body = 'Intro.\n\n## Acceptance tests\n\n- one\n';
    const summaryOf = async (run, results) => {
      state.run = run; state.results = results;
      const { view, stop } = await mount(['2']);
      const line = walk(view).find(e => e.getAttribute('data-part') === 'at-summary');
      stop();
      return [line.textContent, line.getAttribute('title')];
    };
    const passed = [{ text: 'one', status: 'passed' }];
    result = { refused: await summaryOf({ at: '2027-01-02T23:30:00+00:00', published: false }, passed), published: await summaryOf({ at: '2027-01-02T23:30:00+00:00', published: true }, passed),
      none: await summaryOf(null, []) };
    break;
  }
  case 'desc-all-folded': case 'desc-blank': {
    state.rich = true;
    state.body = scenario === 'desc-blank' ? ' \n ' : '## Build\n\n- a\n';
    const { view, stop } = await mount(['2']);
    result = { boxes: view.querySelectorAll('.task-body').length, none: view.querySelectorAll('.task-nobody').map(e => e.textContent), rows: view.querySelectorAll('.desc-fold-head').map(e => e.textContent) };
    stop();
    break;
  }
  case 'at-empty': {
    state.rich = true;
    const { view, stop } = await mount(['2']);
    const part = p => walk(view).filter(e => e.getAttribute('data-part') === p);
    result = { empty: part('at-empty').map(e => e.textContent), lists: part('at-list').length, triage: part('triage-criteria').length, story: part('task-body')[0]?.textContent };
    stop();
    break;
  }
  case 'at-edit': {
    state.rich = true;
    state.body = 'Story text.\n\n## Acceptance tests\n\n- given a, when b, then c\n';
    const { view, stop } = await mount(['2']);
    walk(view).find(e => e.getAttribute('data-action') === 'edit-task').fire('click'); await settle();
    const form = view.querySelectorAll('.task-edit')[0];
    const part = p => walk(form).find(e => e.getAttribute('data-part') === p);
    const textareas = walk(form).filter(e => e.tagName === 'textarea');
    const loaded = { story: textareas[0].value, at: part('at-input').value, label: part('at-field').textContent, hint: part('at-input').getAttribute('placeholder') };
    part('at-input').value = '  given 1, when 2, then 3 \n\n\ngiven 4, when 5, then 6\n';
    form.fire('submit'); await settle();
    const withAt = sent.at(-1).body.body;
    part('at-input').value = '\n  \n';
    form.fire('submit'); await settle();
    const without = sent.at(-1).body.body;
    stop();
    result = { loaded, withAt, without };
    break;
  }
  case 'at-new': {
    const { view, stop } = await mount([]);
    view.querySelectorAll('.tb-new')[0].fire('click'); await settle();
    const form = walk(view).find(e => e.tagName === 'form' && e.hasClass('card'));
    const part = p => walk(form).find(e => e.getAttribute('data-part') === p);
    const fields = { label: part('at-field').textContent, hint: part('at-input').getAttribute('placeholder') };
    const inputs = walk(form);
    inputs.find(e => e.tagName === 'input' && e.getAttribute('maxlength')).value = 'T';
    walk(form).filter(e => e.tagName === 'textarea')[0].value = 'The story';
    part('at-input').value = 'given a, when b, then c\n\ngiven d, when e, then f';
    form.fire('submit'); await settle();
    const withAt = sent.at(-1).body.body;
    const view2 = (await mount([])).view;
    view2.querySelectorAll('.tb-new')[0].fire('click'); await settle();
    const form2 = walk(view2).find(e => e.tagName === 'form' && e.hasClass('card'));
    walk(form2).filter(e => e.tagName === 'textarea')[0].value = 'The story';
    form2.fire('submit'); await settle();
    const without = sent.at(-1).body.body;
    stop();
    result = { fields, withAt, without };
    break;
  }
  case 'head-buttons': case 'head-empty': {
    // #860: the head has a quiet Select and View ▾ and an outlined "+ New task", blue only while the list is empty; "In the
    // pool" is a tab of the triage filter and keeps only the tasks in the pool.
    state.rich = scenario === 'head-buttons';
    state.empty = scenario === 'head-empty';
    const { view, stop } = await mount([]);
    const cls = e => (e ? e.className || '' : null);
    const head = walk(view).find(e => e.getAttribute('data-part') === 'tasks-head');
    const blue = walk(view).filter(e => (e.tagName === 'button' || e.tagName === 'summary') && /(^| )bt p( |$)/.test(cls(e) || '')).map(e => e.textContent);
    const tabs = view.querySelectorAll('.tb-stat').map(b => b.textContent);
    const viewMenu = walk(view).find(e => e.getAttribute('data-part') === 'view-menu');
    const viewItems = viewMenu ? walk(viewMenu).filter(e => e.tagName === 'button').map(b => b.textContent) : [];
    const rowMenus = view.querySelectorAll('.tt-item').filter(r => walk(r).some(e => e.tagName === 'button' && (e.getAttribute('data-action') === 'more' || e.getAttribute('data-action') === 'triage-again' || e.textContent === '⋯'))).length;
    const pool = view.querySelectorAll('.tb-pool')[0];
    pool?.fire('click'); await settle();
    const inPool = ids(view);
    const poolOn = pool ? view.querySelectorAll('.tb-pool')[0].getAttribute('aria-pressed') : null;
    const clearShown = view.querySelectorAll('.tb-clear')[0]?.hidden === false;
    view.querySelectorAll('.tb-stat').find(b => b.textContent.startsWith('All'))?.fire('click'); await settle();
    const allAgain = ids(view);
    stop();
    result = {
      select: cls(view.querySelectorAll('.tb-select')[0]), view: cls(viewMenu ? walk(viewMenu).find(e => e.tagName === 'summary') : null),
      newTask: cls(view.querySelectorAll('.tb-new')[0]), blue, tabs, viewItems, rowMenus, inPool, poolOn, clearShown, allAgain,
      oldBoxes: walk(head || view).filter(e => ['columns-menu', 'group-menu'].includes(e.getAttribute('data-part'))).length,
    };
    break;
  }
  case 'group-panel': {
    // #860: the group panel has one blue next step (1 ready task of group 10 is not in the pool) and ⋯ with the rest, Close
    // group last in red; Add N ready posts each ready task to the pool.
    state.rich = true;
    const { view, stop } = await mount(['10']);
    const row = walk(view).find(e => e.getAttribute('data-part') === 'group-actions');
    const blue = row ? walk(row).filter(e => e.tagName === 'button' && /(^| )bt p( |$)/.test(e.className || '')).map(e => e.textContent) : [];
    const menu = row ? walk(row).find(e => e.getAttribute('data-part') === 'group-menu') : null;
    const items = menu ? walk(menu).filter(e => e.tagName === 'button').map(e => e.getAttribute('data-action')) : [];
    const red = menu ? walk(menu).filter(e => e.tagName === 'button' && e.hasClass('nb-red')).map(e => e.getAttribute('data-action')) : [];
    const line = row ? walk(row).find(e => e.getAttribute('data-part') === 'group-line')?.textContent : null;
    const add = row ? walk(row).find(e => e.getAttribute('data-action') === 'add-ready') : null;
    add?.fire('click'); await settle(); await settle();
    stop();
    result = { blue, items, red, line, posted: sent.filter(x => x.path.endsWith('/pool')).map(x => x.body.id) };
    break;
  }
  case 'group-run-summary': {
    // Task 269: the group panel has "Run pool for this group"; it opens a read-only summary with Cancel only and writes nothing.
    state.rich = true;
    const { view, stop } = await mount(['10']);
    const button = walk(view).find(e => e.getAttribute('data-action') === 'run-pool-group');
    const before = view.querySelectorAll('.card').filter(c => c.getAttribute('data-part') === 'group-run-summary').length;
    button?.fire('click'); await settle();
    const box = walk(view).find(e => e.getAttribute('data-part') === 'group-run-summary');
    const buttons = box ? walk(box).filter(e => e.tagName === 'button').map(b => b.textContent) : [];
    const writes = calls.filter(c => c.startsWith('POST') || c.startsWith('PUT'));
    const text = box ? box.textContent : '';
    const cancel = box ? walk(box).find(e => e.getAttribute('data-action') === 'cancel-group-run') : null;
    cancel?.fire('click'); await settle();
    const afterCancel = walk(view).filter(e => e.getAttribute('data-part') === 'group-run-summary').length;
    stop();
    result = { label: button?.textContent ?? null, before, buttons, text, writes, afterCancel, summaryCalls: calls.filter(c => c.includes('/pool/group/10/summary')) };
    break;
  }
  case 'group-run-confirm': {
    // Task 269, slice 2: opening the summary sends nothing; only the Confirm click posts the run.
    state.rich = true;
    const { view, stop } = await mount(['10']);
    const button = walk(view).find(e => e.getAttribute('data-action') === 'run-pool-group');
    button?.fire('click'); await settle();
    const writesBefore = calls.filter(c => c.startsWith('POST') || c.startsWith('PUT'));
    const confirm = walk(view).find(e => e.getAttribute('data-action') === 'confirm-group-run');
    confirm?.fire('click'); await settle();
    const writesAfter = calls.filter(c => c.startsWith('POST') || c.startsWith('PUT'));
    const afterConfirm = walk(view).filter(e => e.getAttribute('data-part') === 'group-run-summary').length;
    stop();
    result = { writesBefore, writesAfter, afterConfirm };
    break;
  }
  case 'group-link-proposals': {
    // #823: "Propose links" shows each proposal as a checkbox with its reason and the refused ones; only Confirm sends the checked links, before the run.
    state.rich = true;
    state.post = async path => (path.endsWith('/link-plan') ? { token: 'abc123' } : {});
    state.plan = { state: 'done', error: null,
      links: [{ task: '12', dependsOn: '11', reason: 'Task 12 calls the API task 11 adds.' }, { task: '13', dependsOn: '11', reason: 'Also uses it.' }],
      refused: [{ task: '11', dependsOn: '12', reason: 'x', why: 'It would close a dependency circle.' }] };
    const { view, stop } = await mount(['10']);
    const open = async () => {
      walk(view).find(e => e.getAttribute('data-action') === 'run-pool-group')?.fire('click'); await settle();
      const box = walk(view).find(e => e.getAttribute('data-part') === 'group-run-summary');
      walk(box).find(e => e.getAttribute('data-action') === 'propose-links')?.fire('click'); await settle(); await settle();
      return walk(view).find(e => e.getAttribute('data-part') === 'group-run-summary');
    };
    const writes = () => calls.filter(c => c.startsWith('POST') || c.startsWith('PUT'));
    let box = await open();
    const buttons = walk(box).filter(e => e.tagName === 'button').map(b => b.textContent);
    const boxes = walk(box).filter(e => e.tagName === 'input');
    const proposals = walk(box).filter(e => e.tagName === 'strong').map(e => e.textContent);
    const refused = walk(box).find(e => e.getAttribute('data-part') === 'link-refused')?.textContent ?? '';
    const writesBefore = writes();
    boxes[1].checked = false;                       // the person unticks the second proposal
    walk(box).find(e => e.getAttribute('data-action') === 'cancel-group-run')?.fire('click'); await settle();
    const writesCancel = writes();
    // Cancel sent nothing more; open again and confirm with one box unticked.
    box = await open();
    walk(box).filter(e => e.tagName === 'input')[1].checked = false;
    walk(box).find(e => e.getAttribute('data-action') === 'confirm-group-run')?.fire('click'); await settle(); await settle();
    const writesAfter = writes();
    const sentLinks = (sent.find(x => x.path.endsWith('/links'))?.body.links) ?? [];
    stop();
    result = { buttons, proposals: proposals.slice(0, 1), refused, writesBefore, writesCancel, writesAfter: writesAfter.filter((w, i) => i === 0 || w !== writesAfter[i - 1]), sentLinks };
    break;
  }
  case 'bulk-triage': case 'triage-queue': {
    // Task 526: Triage again queues the ticked tasks one at a time and shows "n of m"; a 409 from a running triage is waited out.
    state.rich = true;
    const queued = []; const seen = []; const active = new Set(); let maxActive = 0; let refused = 0;
    let view, bar = () => view.querySelectorAll('.bulk-bar')[0];
    state.post = async path => {
      const m = /\/tasks\/(\d+)\/triage$/.exec(path);
      if (!m) return {};
      if (scenario === 'triage-queue' && queued.length === 1 && refused === 0) { refused++; throw Object.assign(new Error('Task 3 is being triaged.'), { status: 409 }); }
      queued.push(m[1]);
      active.add(m[1]); maxActive = Math.max(maxActive, active.size);
      seen.push(bar().textContent);
      return { id: 'j' + m[1], isActive: true, status: 'running' };
    };
    state.jobs = path => { const id = /j(\d+)$/.exec(path)[1]; active.delete(id); return { job: { id: 'j' + id, isActive: false, status: id === '4' ? 'failed' : 'succeeded', message: 'x' } }; };
    ({ view } = await mount([]));
    view.querySelectorAll('.tb-select')[0].fire('click'); await settle(); // Select turns the checkboxes on (task 646)
    const checks = view.querySelectorAll('.tree-check');
    const pick = id => { const c = checks.find(x => x.getAttribute('aria-label') === `Select #${id}`); c.checked = true; c.fire('click'); };
    pick(3); pick(4); pick(1);
    // #860: the bar's buttons by action, the blue ones apart; Triage again is an item of the bar's ⋯.
    const buttons = tags(bar(), 'button').map(b => b.dataset.action);
    const blue = tags(bar(), 'button').filter(b => /(^| )bt p( |$)/.test(b.className || b.attrs.class || '')).map(b => b.textContent);
    const say = (tags(bar(), 'span').find(x => x.dataset.part === 'selection-count') || {}).textContent;
    const before = lists();
    const run = tags(bar(), 'button').find(b => b.dataset.action === 'triage-again');
    const clicked = run.fire('click');
    await settle(); await settle(); await settle();
    result = { buttons, blue, say, queued, seen, maxActive, refused, listsAfter: lists() - before, barHidden: bar().hidden === true || bar().attrs.hidden !== undefined,
      pageText: view.textContent.includes('409'), triageCalls: calls.filter(c => c.endsWith('/triage')) };
    break;
  }
  case 'add-task': {
    // Task 597: after Add task the form is cleared and closed, a second press adds nothing, and a not triaged row offers Run triage.
    state.rich = true;
    state.post = async path => { if (/\/tasks$/.test(path)) { await settle(); } return {}; };
    const { view } = await mount([]);
    view.querySelectorAll('.tb-new')[0].fire('click');
    const formOf = () => tags(view, 'form').find(f => f.dataset.part === 'new-task-form');
    const form = formOf();
    const [title] = tags(form, 'input');
    title.value = 'First task';
    const submit = () => form.fire('submit');
    submit(); submit(); await settle(); await settle();
    const rowsWithRun = view.querySelectorAll('.tt-tri').map(b => b.textContent).filter(t => t === 'Not triaged'); // a not triaged row says so in one chip (task 646)
    result = { posts: sent.filter(x => /\/tasks$/.test(x.path)).length, formOpen: !!formOf(), titleAfter: title.value, rowsWithRun, listsAfter: lists() };
    break;
  }
  default: throw new Error('unknown scenario ' + scenario);
}
console.log(JSON.stringify(result));
process.exit(0);
