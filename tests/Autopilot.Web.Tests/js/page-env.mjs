// A small fake browser for the page tests that run in the shared Node runner (tests/Autopilot.Web.Tests/NodeRunner.cs).
// A script imports this file, calls install({ routes }) and then imports and renders the real wwwroot page modules:
//   const env = await import('<this file>');  const e = env.install({ routes: env.poolRoutes() });
// install() puts the fake document, fetch, localStorage, location, timers and a few more globals in place and returns the
// handle `e`: e.element(tag), e.settle(), e.calls, e.sent, e.tick(), e.toasts, e.dialog. The runner puts every global back
// after the script, so the next test starts clean. Nothing here is a model of the real DOM: it does what the pages need.

const SVG_TAGS = new Set(['svg', 'path', 'circle']);

// ---- selectors: tag, .class, #id, [attr], [attr="v"], :not(compound), comma lists, descendant and child combinators ----

function splitTop(text, separators) {
  const parts = []; let depth = 0; let quote = ''; let current = '';
  for (const c of text) {
    if (quote) { if (c === quote) quote = ''; current += c; continue; }
    if (c === '"' || c === "'") { quote = c; current += c; continue; }
    if (c === '[' || c === '(') depth++;
    if (c === ']' || c === ')') depth--;
    if (depth === 0 && separators.includes(c)) { parts.push(current); current = ''; if (c === '>') parts.push('>'); continue; }
    current += c;
  }
  parts.push(current);
  return parts;
}

function parseCompound(text) {
  const out = { tag: null, classes: [], id: null, attrs: [], nots: [] };
  let i = 0;
  const name = () => { const m = /^[\w-]+/.exec(text.slice(i)); if (!m) return ''; i += m[0].length; return m[0]; };
  if (text[0] === '*') i = 1; else if (/[a-zA-Z]/.test(text[0] ?? '')) out.tag = name().toLowerCase();
  while (i < text.length) {
    const c = text[i];
    if (c === '.') { i++; out.classes.push(name()); }
    else if (c === '#') { i++; out.id = name(); }
    else if (c === '[') {
      const end = text.indexOf(']', i);
      const body = text.slice(i + 1, end);
      const m = /^([\w-]+)(?:([~^$*]?=)"?([^"]*)"?)?$/.exec(body);
      out.attrs.push({ name: m[1], op: m[2] ?? null, value: m[3] ?? null });
      i = end + 1;
    } else if (c === ':') {
      const m = /^::?([\w-]+)(\()?/.exec(text.slice(i));
      i += m[0].length;
      if (m[2]) {
        let depth = 1; const start = i;
        while (i < text.length && depth) { if (text[i] === '(') depth++; if (text[i] === ')') depth--; i++; }
        if (m[1] === 'not') out.nots.push(parseCompound(text.slice(start, i - 1).trim()));
      }
    } else i++;
  }
  return out;
}

function matchCompound(el, c) {
  if (c.tag && el.tagName.toLowerCase() !== c.tag) return false;
  if (c.id && el.attrs.id !== c.id) return false;
  const classes = el.className.split(/\s+/);
  if (c.classes.some(x => !classes.includes(x))) return false;
  for (const a of c.attrs) {
    const v = el.getAttribute(a.name);
    if (v === null) return false;
    if (a.op === '=' && v !== a.value) return false;
    if (a.op === '^=' && !v.startsWith(a.value)) return false;
    if (a.op === '$=' && !v.endsWith(a.value)) return false;
    if (a.op === '*=' && !v.includes(a.value)) return false;
    if (a.op === '~=' && !v.split(/\s+/).includes(a.value)) return false;
  }
  return !c.nots.some(n => matchCompound(el, n));
}

function matchComplex(el, parts) {
  // parts: [compound, combinator, compound, ...] from the left; match from the right.
  let i = parts.length - 1;
  if (!matchCompound(el, parts[i])) return false;
  let node = el;
  while (i > 0) {
    const combinator = parts[i - 1]; const target = parts[i - 2];
    if (combinator === '>') { node = node.parentNode; if (!(node instanceof FakeElement) || !matchCompound(node, target)) return false; }
    else {
      node = node.parentNode;
      while (node instanceof FakeElement && !matchCompound(node, target)) node = node.parentNode;
      if (!(node instanceof FakeElement)) return false;
    }
    i -= 2;
  }
  return true;
}

const parsed = new Map();
function parseSelector(selector) {
  if (!parsed.has(selector)) {
    parsed.set(selector, splitTop(selector, [',']).map(s => s.trim()).filter(Boolean).map(complex => {
      const tokens = splitTop(complex, [' ', '>']).map(t => t.trim()).filter(Boolean);
      const parts = [];
      for (const t of tokens) { if (t === '>') parts.push('>'); else { if (parts.length && parts[parts.length - 1] !== '>') parts.push(' '); parts.push(parseCompound(t)); } }
      return parts;
    }));
  }
  return parsed.get(selector);
}

// ---- nodes ----

export class FakeNode {
  constructor() { this.parentNode = null; }
  remove() { if (this.parentNode) this.parentNode.children = this.parentNode.children.filter(c => c !== this); this.parentNode = null; }
}

export class FakeText extends FakeNode {
  constructor(text) { super(); this.text = String(text); }
  get textContent() { return this.text; }
  get data() { return this.text; }
}

let rowLayout = false;
let activeDocument = null;

export class FakeElement extends FakeNode {
  constructor(tag) {
    super();
    this.tagName = String(tag); this.children = []; this.attrs = {}; this.listeners = {}; this.style = { cssText: '', setProperty() {} };
    this.className = ''; this.value = ''; this.open = false; this.disabled = false; this.checked = false; this.readOnly = false; this.innerHTML = '';
    this.scrollHeight = 0; this.offsetHeight = 0; this.offsetWidth = 0; this.title = '';
  }
  get hidden() { return 'hidden' in this.attrs; }
  set hidden(v) { if (v) this.attrs.hidden = ''; else delete this.attrs.hidden; }
  get id() { return this.attrs.id ?? ''; }
  set id(v) { this.attrs.id = String(v); }
  get isConnected() { return true; }
  get dataset() { const el = this; return new Proxy({}, { get: (_, k) => el.attrs['data-' + String(k).replace(/[A-Z]/g, m => '-' + m.toLowerCase())] }); }
  get classList() {
    const el = this;
    const names = () => el.className.split(/\s+/).filter(Boolean);
    return {
      add: c => { if (!names().includes(c)) el.className = [...names(), c].join(' '); },
      remove: c => { el.className = names().filter(x => x !== c).join(' '); },
      contains: c => names().includes(c),
      toggle(c, on) { const has = names().includes(c); const want = on === undefined ? !has : !!on; if (want) this.add(c); else this.remove(c); return want; },
    };
  }
  get textContent() { return this.children.map(c => c.textContent).join(''); }
  set textContent(v) { this.replaceChildren(String(v)); }
  get childElementCount() { return this.children.filter(c => c instanceof FakeElement).length; }
  get firstChild() { return this.children[0] ?? null; }
  setAttribute(k, v) { this.attrs[k] = String(v); if (k === 'class') this.className = String(v); }
  getAttribute(k) { if (k === 'class') return this.className || (k in this.attrs ? this.attrs[k] : null); return k in this.attrs ? this.attrs[k] : null; }
  hasAttribute(k) { return k in this.attrs; }
  removeAttribute(k) { delete this.attrs[k]; }
  addEventListener(type, fn) { (this.listeners[type] ??= []).push(fn); }
  removeEventListener(type, fn) { this.listeners[type] = (this.listeners[type] ?? []).filter(f => f !== fn); }
  focus() { if (activeDocument) activeDocument.activeElement = this; }
  blur() { if (activeDocument?.activeElement === this) activeDocument.activeElement = null; }
  showModal() { this.open = true; }
  close() { this.open = false; }
  getBoundingClientRect() {
    const i = rowLayout && this.parentNode ? this.parentNode.children.indexOf(this) : 0;
    return rowLayout ? { top: i * 34, left: 0, height: 34, width: 100, bottom: i * 34 + 34, right: 100 } : { top: 0, left: 0, height: 0, width: 0, bottom: 0, right: 0 };
  }
  contains(n) { for (let x = n; x; x = x.parentNode) if (x === this) return true; return false; }
  append(...items) {
    for (const item of items) {
      if (item instanceof FakeFragment) { const moved = [...item.children]; item.children = []; for (const m of moved) this.append(m); continue; }
      const node = item instanceof FakeNode ? item : new FakeText(item);
      node.remove(); node.parentNode = this; this.children.push(node);
    }
  }
  prepend(...items) { const keep = [...this.children]; this.children = []; for (const c of keep) c.parentNode = null; this.append(...items, ...keep); }
  replaceChildren(...items) { for (const c of this.children) c.parentNode = null; this.children = []; this.append(...items); }
  replaceWith(next) {
    const parent = this.parentNode; if (!parent) return;
    const at = parent.children.indexOf(this);
    next.remove(); next.parentNode = parent; parent.children.splice(at, 1, next); this.parentNode = null;
  }
  after(node) { const p = this.parentNode; node.remove(); p.children.splice(p.children.indexOf(this) + 1, 0, node); node.parentNode = p; }
  matches(selector) { return parseSelector(selector).some(parts => matchComplex(this, parts)); }
  closest(selector) { for (let n = this; n instanceof FakeElement; n = n.parentNode) if (n.matches(selector)) return n; return null; }
  querySelectorAll(selector, out = []) {
    for (const c of this.children) if (c instanceof FakeElement) { if (c.matches(selector)) out.push(c); c.querySelectorAll(selector, out); }
    return out;
  }
  querySelector(selector) { return this.querySelectorAll(selector)[0] ?? null; }
  /** Runs the listeners of `type` on this element and then its parents (a bubbling event). Returns the event. */
  fire(type, init = {}) {
    const results = [];
    const e = { type, target: this, currentTarget: this, stopped: false, prevented: false, defaultPrevented: false, ...init,
      preventDefault() { this.prevented = true; this.defaultPrevented = true; }, stopPropagation() { this.stopped = true; } };
    for (let n = this; n && !e.stopped; n = n.parentNode) {
      e.currentTarget = n;
      for (const fn of n.listeners?.[type] ?? []) results.push(fn(e));
    }
    e.results = results;
    return e;
  }
  dispatchEvent(ev) { return this.fire(ev.type, ev); }
  /** A click; the returned promise ends when the handlers (they may be async) have ended. */
  click() { const e = this.fire('click'); return Promise.all(e.results); }
}

export class FakeFragment extends FakeElement { constructor() { super('#fragment'); } }

// ---- the environment ----

/** A reply with a status other than 200 (or any body) from a route: new Reply({ error: 'no' }, 409). */
export class Reply { constructor(body, status = 200) { this.body = body; this.status = status; } }

/**
 * Puts the fake browser in place. `routes` is a handler or a list of handlers, each `(method, path, body, pathAndQuery)`
 * returning a body (any JSON value), a Reply, or undefined for "not mine"; a path nobody answers is a 404.
 * Options: rowLayout (every element is 34px high and stacked in its parent, for the drag of the Pool queue),
 * hash (the starting location.hash), storage (initial localStorage values).
 */
export function install({ routes = [], rowLayout: rows = false, hash = '', storage = {} } = {}) {
  rowLayout = rows;
  const handlers = Array.isArray(routes) ? routes : [routes];
  const calls = [];
  const sent = [];
  const intervals = [];
  const named = new Map();
  const doc = {
    body: new FakeElement('body'), documentElement: new FakeElement('html'), activeElement: null, hidden: false, title: '', readyState: 'complete',
    createElement: t => new FakeElement(t),
    createElementNS: (_ns, t) => new FakeElement(SVG_TAGS.has(t) ? t : t),
    createDocumentFragment: () => new FakeFragment(),
    createTextNode: t => new FakeText(t),
    getElementById: id => { if (!named.has(id)) { const el = new FakeElement(id === 'dialog' ? 'dialog' : 'div'); el.attrs.id = id; named.set(id, el); } return named.get(id); },
    addEventListener() {}, removeEventListener() {},
    querySelector: sel => doc.body.querySelector(sel), querySelectorAll: sel => doc.body.querySelectorAll(sel),
  };
  activeDocument = doc;
  const store = new Map(Object.entries(storage));
  const location = { hash, href: 'http://localhost/' + hash, replace(to) { location.replaced = to; }, reload() { location.reloaded = true; } };
  const windowListeners = {};
  Object.assign(globalThis, {
    Node: FakeNode, document: doc, location, window: globalThis, CSS: { escape: s => String(s) },
    history: { replaceState(_s, _t, url) { location.hash = url; } },
    localStorage: { getItem: k => (store.has(k) ? store.get(k) : null), setItem: (k, v) => { store.set(k, String(v)); }, removeItem: k => { store.delete(k); }, clear: () => store.clear() },
    addEventListener: (t, f) => { (windowListeners[t] ??= []).push(f); }, removeEventListener: (t, f) => { windowListeners[t] = (windowListeners[t] ?? []).filter(x => x !== f); },
    scrollTo() {}, scrollBy() {}, innerHeight: 800, innerWidth: 1280,
    requestAnimationFrame: f => setTimeout(f, 0),
    setInterval: (fn, ms) => { const t = { fn, ms, live: true, unref() {} }; intervals.push(t); return t; },
    clearInterval: t => { if (t) t.live = false; },
  });
  globalThis.fetch = async (url, options = {}) => {
    const full = String(url).replace(/^\/api/, '');
    const path = full.split('?')[0];
    const method = options.method ?? 'GET';
    const body = options.body ? JSON.parse(options.body) : undefined;
    calls.push(`${method} ${path}`);
    if (method !== 'GET') sent.push({ method, path, body });
    let out;
    for (const handler of handlers) { out = await handler(method, path, body, full); if (out !== undefined) break; }
    const reply = out instanceof Reply ? out : out === undefined ? new Reply({ error: `No fake route for ${method} ${path}` }, 404) : new Reply(out);
    return { ok: reply.status < 400, status: reply.status, headers: { get: () => null }, text: async () => (reply.body === undefined ? '' : JSON.stringify(reply.body)) };
  };
  const settle = async () => { for (let i = 0; i < 12; i++) await new Promise(r => setImmediate(r)); await new Promise(r => setTimeout(r, 5)); };
  return {
    document: doc, location, calls, sent, intervals, settle, listeners: windowListeners,
    element: tag => new FakeElement(tag),
    get toasts() { return doc.getElementById('toasts'); },
    get dialog() { return doc.getElementById('dialog'); },
    /** Runs the callback of every interval that is still live, like the passing of its period. */
    tick: async () => { for (const t of intervals.filter(x => x.live)) await t.fn(); await settle(); },
    /** The calls whose text starts with the prefix, for example e.count('GET /projects/k/pool/status'). */
    count: prefix => calls.filter(c => c.startsWith(prefix)).length,
    fire: type => { for (const f of windowListeners[type] ?? []) f({ type }); },
  };
}

// ---- routes of the pages ----

const at = '2026-11-29T12:48:00Z';

/** The Tasks page: the two-task list and tree, a detail per task (override fields with `detail`). */
export function tasksRoutes({ detail = {}, key = 'k' } = {}) {
  const base = `/projects/${key}`;
  const item = id => ({ id, title: `Task ${id}`, triage: null, lastRun: null, inPool: false });
  return (method, path) => {
    if (method === 'PUT') return { version: 2 };
    if (method !== 'GET') return {};
    if (path === `${base}/tasks/tree`) return [{ id: 1, title: 'Task 1', status: 'not started', children: [] }, { id: 2, title: 'Task 2', status: 'not started', children: [] }];
    if (path === `${base}/tasks`) {
      return { page: 1, pageSize: 200, total: 2, items: [item(1), item(2)], counts: { all: 2, needsHuman: 0, agentReady: 0, notTriaged: 2, stale: 0 },
        status: { busy: false, owner: 'x' }, triageJobs: {}, activeJobs: {}, localTasks: true, legacyTaskFiles: false,
        cards: { 1: { dots: [], stages: [], detail: { meta: [], result: '-', note: '-' }, outsideAutopilot: false }, 2: { dots: [], stages: [], detail: { meta: [], result: '-', note: '-' }, outsideAutopilot: true } } };
    }
    const m = new RegExp(`^${base}/tasks/(\\d+)$`).exec(path);
    if (m) {
      return { task: { id: Number(m[1]), number: Number(m[1]), title: `Task ${m[1]}`, body: '', labels: [], state: 'open', closed: false, author: 'me', createdAt: at, ...detail },
        triage: null, triageJob: null, comments: [], history: [] };
    }
    return undefined;
  };
}

/**
 * The Pool page: GET pool, pool/status, pool/tasks, pool/models, autopilot-mode, schedule and the move/run/resume posts.
 * `status` overrides fields of the status body; `queue` is the pool order as [id, title] pairs.
 */
export function poolRoutes({ status = {}, queue = [['11', 'First'], ['12', 'Second'], ['13', 'Third'], ['14', 'Fourth']], key = 'demo', failMoves = false } = {}) {
  const base = `/projects/${key}`;
  const order = queue.map(([id, title]) => ({ id, title }));
  const settings = { concurrency: 2, maxConcurrency: 4, overlap: 'off', serialPaths: [], unattended: false, masterEnabled: false, maxAgentRuns: 0, stopAtUsagePercent: 80, integrationEnabled: true, selfCheckMinutes: 20, alwaysAsk: [], defaults: {}, retries: 1 };
  const body = () => ({
    status: 'Idle', subStatus: '', busy: false, pause: null, queue: order.map(r => ({ id: r.id, title: r.title, readiness: 'ready' })), slots: [], parked: [], settings,
    integration: { enabled: true, baseBranch: 'main', branch: 'integration/x', merges: [] }, agentRunsToday: 0, waitCounts: { slot: order.length, you: 0, other: 0, pool: 0 },
    progress: { done: 0, total: order.length, inRun: 0 }, timeline: [{ time: new Date().toISOString(), event: 'Enqueue' }], estimate: null, ...status,
  });
  const handler = (method, path, request) => {
    if (method === 'POST' && new RegExp(`^${base}/pool/[^/]+/move$`).test(path)) {
      if (failMoves) return new Reply({ error: 'The pool is busy.' }, 409);
      const id = path.split('/')[4];
      const from = order.findIndex(r => r.id === id);
      const [row] = order.splice(from, 1);
      order.splice(request.position - 1, 0, row);
      return {};
    }
    if (method === 'POST') return path.endsWith('/pool/resume') ? { resumed: false } : path.endsWith('/pool/integration/pr') ? { url: 'https://example.test/pr/1' } : {};
    if (path === `${base}/pool/status`) return body();
    if (path === `${base}/pool/tasks`) return { counts: null };
    if (path === `${base}/pool/models`) return { model: '', effort: '', knownModels: [], efforts: [], roles: [], problems: [] };
    if (path === `${base}/pipelines`) return { currentName: '' };
    if (path.split('?')[0] === `${base}/insights`) return null;
    if (path === '/autopilot-mode') return { enabled: false, stayHuman: [] };
    if (path === `${base}/schedule`) return { set: false };
    if (path === `${base}/pool`) return order.map((r, i) => ({ id: r.id, title: r.title, position: i + 1 }));
    return {};
  };
  handler.order = () => order.map(r => r.id);
  return handler;
}
