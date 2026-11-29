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
  setAttribute(k, v) { this.attrs[k] = String(v); if (k === 'class') this.className = String(v); if (k.startsWith('data-')) this.dataset[k.slice(5)] = String(v); }
  getAttribute(k) { return this.attrs[k] ?? null; }
  removeAttribute(k) { delete this.attrs[k]; }
  addEventListener(type, fn) { (this.listeners[type] ??= []).push(fn); }
  focus() {}
  append(...items) {
    for (const item of items) {
      if (item instanceof FakeFragment) { const moved = [...item.children]; item.children = []; for (const m of moved) this.append(m); continue; }
      const node = item instanceof FakeNode ? item : new FakeText(item);
      node.remove(); node.parentNode = this; this.children.push(node);
    }
  }
  replaceChildren() { for (const c of this.children) c.parentNode = null; this.children = []; }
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
globalThis.document = {
  createElement: t => new FakeElement(t),
  createElementNS: (_ns, t) => new FakeElement(t),
  createDocumentFragment: () => new FakeFragment(),
  createTextNode: t => new FakeText(t),
  getElementById: () => new FakeElement('div'),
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
const state = { busy: false, triage: {} };
const item = id => ({ id, title: `Task ${id}`, triage: null, lastRun: null, inPool: false });
globalThis.__api = {
  get: async path => {
    calls.push('GET ' + path.replace('/projects/k', ''));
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
  post: async path => { calls.push('POST ' + path.replace('/projects/k', '')); return {}; },
  put: async path => { calls.push('PUT ' + path.replace('/projects/k', '')); return {}; },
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

let result;
switch (scenario) {
  case 'visit': {
    const { view, stop } = await mount([]);
    const afterOpen = { calls: [...calls], lists: lists(), trees: trees() };
    const rows = view.querySelectorAll('.tt-item');
    rows[1].fire('click'); await settle();             // select another task: the detail loads, the list does not
    const afterSelect = { lists: lists(), trees: trees() };
    buttonText(view, 'Refresh').fire('click'); await settle();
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
    const hasForm = view.querySelectorAll('.card').some(c => c.textContent.includes('Save changes'));
    const panels = view.querySelectorAll('.pdetail').length;
    const tabs = tabsOf();
    view.querySelectorAll('.tt-item')[0].fire('click'); await settle();
    const pipelineTabs = tabsOf().filter(t => t === 'progress');
    stop();
    result = { tabs, selected, hasForm, panels, pipelineTabs };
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
    view.querySelectorAll('.tt-close')[0].fire('click'); await settle();
    const closed = { detail: layout().hasClass('has-detail'), panels: panels() };
    stop();
    result = { openDetail: open.detail, openPanels: open.panels, rows: open.rows, clickedDetail: clicked.detail, clickedPanels: clicked.panels,
      selected: clicked.selected, closedDetail: closed.detail, closedPanels: closed.panels, lists: lists() };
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
  default: throw new Error('unknown scenario ' + scenario);
}
console.log(JSON.stringify(result));
process.exit(0);
