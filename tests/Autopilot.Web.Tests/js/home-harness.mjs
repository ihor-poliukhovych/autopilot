// Runs the real home page module (wwwroot/js/home.js) against a small fake DOM and a fake fetch.
// Usage: node home-harness.mjs <scenario> <js folder>. Prints one JSON object; HomePageTests asserts on it.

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
    this.tagName = String(tag).toUpperCase(); this.children = []; this.attrs = {}; this.listeners = {}; this.style = { cssText: '' };
    this.className = ''; this.value = ''; this.dataset = {}; this.hidden = false; this.disabled = false;
    const self = this;
    this.classList = {
      add: c => { if (!self.hasClass(c)) self.className = (self.className + ' ' + c).trim(); },
      remove: c => { self.className = self.className.split(/\s+/).filter(x => x && x !== c).join(' '); },
      toggle: (c, on) => { if (on ?? !self.hasClass(c)) self.classList.add(c); else self.classList.remove(c); },
      contains: c => self.hasClass(c),
    };
  }
  hasClass(c) { return this.className.split(/\s+/).includes(c); }
  get textContent() { return this.children.map(c => c.textContent).join(''); }
  set textContent(v) { this.replaceChildren(); this.append(String(v)); }
  setAttribute(k, v) { this.attrs[k] = String(v); if (k === 'class') this.className = String(v); if (k.startsWith('data-')) this.dataset[k.slice(5).replace(/-(\w)/g, (_, c) => c.toUpperCase())] = String(v); }
  getAttribute(k) { return k === 'class' ? this.className : (this.attrs[k] ?? null); }
  hasAttribute(k) { return k in this.attrs; }
  removeAttribute(k) { delete this.attrs[k]; }
  addEventListener(type, fn) { (this.listeners[type] ??= []).push(fn); }
  removeEventListener() {}
  focus() {}
  append(...items) {
    for (const item of items) {
      const node = item instanceof FakeNode ? item : new FakeText(item);
      node.remove(); node.parentNode = this; this.children.push(node);
    }
  }
  replaceChildren(...items) { for (const c of this.children) c.parentNode = null; this.children = []; this.append(...items); }
  matches(sel) {
    const re = /([a-zA-Z][\w-]*)|\.([\w-]+)|\[([\w-]+)(?:="([^"]*)")?\]/g;
    let m; let any = false;
    while ((m = re.exec(sel))) {
      any = true;
      if (m[1] && this.tagName !== m[1].toUpperCase()) return false;
      if (m[2] && !this.hasClass(m[2])) return false;
      if (m[3]) { const v = this.getAttribute(m[3]); if (v === null || (m[4] !== undefined && v !== m[4])) return false; }
    }
    return any;
  }
  querySelectorAll(sel, out = []) { for (const c of this.children) if (c instanceof FakeElement) { if (c.matches(sel)) out.push(c); c.querySelectorAll(sel, out); } return out; }
  querySelector(sel) { return this.querySelectorAll(sel)[0] ?? null; }
  click() { for (const fn of this.listeners.click ?? []) fn({ type: 'click', target: this, preventDefault() {}, stopPropagation() {} }); }
}

const toasts = new FakeElement('div');
globalThis.Node = FakeNode;
globalThis.document = {
  createElement: t => new FakeElement(t),
  createElementNS: (_ns, t) => new FakeElement(t),
  createTextNode: t => new FakeText(t),
  getElementById: id => (id === 'toasts' ? toasts : null),
  activeElement: null,
  hidden: false,
};
globalThis.location = { hash: '' };
globalThis.addEventListener = () => {};
globalThis.removeEventListener = () => {};
globalThis.setTimeout = (fn) => { fn(); return 0; };
globalThis.clearTimeout = () => {};

const calls = [];
let routes = {};
globalThis.fetch = async (url, options = {}) => {
  const method = options.method || 'GET';
  const path = url.replace(/^\/api/, '').split('?')[0];
  calls.push(`${method} ${path}`);
  const handler = routes[`${method} ${path}`];
  const [status, data] = handler ? await handler() : [404, { error: `no route ${method} ${path}` }];
  return { ok: status >= 200 && status < 300, status, headers: { get: () => null }, text: async () => (data === undefined ? '' : JSON.stringify(data)) };
};
const tick = async () => { for (let i = 0; i < 20; i++) await new Promise(r => setImmediate(r)); };

const [, , scenario, srcDir] = process.argv;
const { pathToFileURL } = await import('node:url');
const { resolve } = await import('node:path');
const home = await import(pathToFileURL(resolve(srcDir, 'home.js')).href);

const names = { a: 'Alpha', b: 'Beta', c: 'Gamma' };
const state = { projects: Object.entries(names).map(([key, displayName]) => ({ key, displayName })) };
const iso = '2026-11-30T08:00:00Z';
const text = (r, part) => r.querySelector(`[data-part="${part}"]`)?.textContent ?? null;
const summary = view => view.querySelectorAll('.w-row').map(r => ({
  kind: r.dataset.kind, project: text(r, 'project'), id: r.dataset.id,
  title: text(r, 'title'), task: text(r, 'task'), reason: text(r, 'reason'), age: text(r, 'age'),
  action: r.querySelector('[data-action]').dataset.action, href: r.querySelector('[data-action]').getAttribute('href'),
  actions: r.querySelector('[data-part="actions"]').querySelectorAll('[data-action]').map(a => a.dataset.action),
  openHref: r.querySelector('[data-action="open"]')?.getAttribute('href') ?? null,
  detailHidden: r.querySelector('[data-part="detail"]')?.hidden ?? null,
  fullHidden: r.querySelector('[data-part="full"]')?.hidden ?? null,
  summaryHidden: r.querySelector('[data-part="summary"]')?.hidden ?? null,
  code: r.querySelectorAll('code').map(c => c.textContent),
}));

let result;
async function open() {
  const view = new FakeElement('main');
  await home.render({ view, state });
  await tick();
  return view;
}
switch (scenario) {
  case 'mixed': {
    routes = {
      'GET /projects/a/inbox': () => [200, [
        { kind: 'paused', id: 'pause', title: 'Pool paused', parkReason: 'usage limit', createdAt: iso },
        { kind: 'question', id: 7, title: 'Pick a colour', question: { question: 'Which?' }, createdAt: iso }]],
      'GET /projects/a/inbox/answered': () => [200, [{ id: 1 }, { id: 2 }]],
      'GET /projects/b/inbox': () => [200, [{ kind: 'parked', id: 12, title: 'Stuck task', parkReason: 'gate failed', createdAt: iso }]],
      'GET /projects/b/inbox/answered': () => [200, []],
      'GET /projects/c/inbox': () => [500, { error: 'boom' }],
      'GET /projects/c/inbox/answered': () => [200, []],
      'POST /projects/a/pool/resume': () => [200, {}],
      'POST /projects/b/pool/parked/12/unpark': () => [200, {}],
    };
    const view = await open();
    const rows = summary(view);
    view.querySelectorAll('button').find(b => b.dataset.action === 'resume').click();
    view.querySelectorAll('button').find(b => b.dataset.action === 'retry').click();
    await tick();
    result = {
      rows,
      errors: view.querySelectorAll('[data-part="home-error"]').map(e => ({ project: e.dataset.project, text: e.textContent })),
      decisions: view.querySelectorAll('[data-part="home-decisions"]').map(e => ({ project: e.dataset.project, text: e.textContent, href: e.querySelector('a').getAttribute('href') })),
      empty: view.querySelector('.empty') !== null,
      posts: calls.filter(c => c.startsWith('POST')),
    };
    break;
  }
  case 'reasons': {
    const long = 'Gate rejected the change: see `Autopilot.Core/Gate.cs` and README.md for the findings.\nLine two of the reviewer notes.\nLine three.';
    const parked = [
      [1, 'Gate rejected after review changes: reviewer asked for more'],
      [2, 'Slice 2 failed: the test command failed'],
      [3, 'Build or tests failed after merge, the merge was undone'],
      [4, 'Triage is stale because the integration branch moved'],
      [5, 'something nobody planned for'],
      [6, long],
    ].map(([id, parkReason]) => ({ kind: 'parked', id, title: `Task number ${id}`, parkReason, createdAt: iso }));
    routes = Object.fromEntries(Object.keys(names).flatMap(k => [
      [`GET /projects/${k}/inbox`, () => [200, k === 'a' ? parked : []]], [`GET /projects/${k}/inbox/answered`, () => [200, []]]]));
    const view = await open();
    const before = summary(view);
    const lastIndex = before.findIndex(x => x.id === '6');
    const last = view.querySelectorAll('.w-row')[lastIndex];
    last.querySelector('[data-part="chevron"]').click();
    const afterChevron = summary(view)[lastIndex];
    last.querySelector('[data-part="more"]').click();
    const afterMore = summary(view)[lastIndex];
    result = { before, afterChevron, afterMore, projectChips: view.querySelectorAll('.w-project').length };
    break;
  }
  case 'groups': {
    const mk = (id, parkReason, createdAt) => ({ kind: 'parked', id, title: `Task ${id}`, parkReason, createdAt });
    const unpark = (k, id) => [`POST /projects/${k}/pool/parked/${id}/unpark`, () => [200, {}]];
    routes = {
      'GET /projects/a/inbox': () => [200, [mk(1, 'gate rejected', '2026-11-30T08:00:00Z'), mk(2, 'gate rejected', '2026-11-30T06:00:00Z'), mk(3, 'slice 1 failed', '2026-11-30T05:00:00Z')]],
      'GET /projects/b/inbox': () => [200, [mk(4, 'gate rejected', '2026-11-30T07:00:00Z')]],
      'GET /projects/c/inbox': () => [200, []],
      ...Object.fromEntries(['a', 'b', 'c'].map(k => [`GET /projects/${k}/inbox/answered`, () => [200, []]])),
      ...Object.fromEntries([unpark('a', 1), unpark('a', 2), unpark('a', 3), unpark('b', 4)]),
    };
    const view = await open();
    const groups = () => view.querySelectorAll('.w-group').map(g => ({
      label: g.querySelector('[data-part="group-label"]').textContent,
      ids: g.querySelectorAll('.w-row').map(r => r.dataset.id),
      rowsHidden: g.querySelector('[data-part="group-rows"]').hidden,
    }));
    const initial = groups();
    const gate = () => view.querySelectorAll('.w-group').find(g => g.dataset.group === 'Gate rejected');
    gate().querySelector('[data-part="group-toggle"]').click();
    const collapsedGroups = groups();
    const askedMessages = [];
    globalThis.confirm = m => { askedMessages.push(m); return false; };
    gate().querySelector('[data-part="retry-all"]').click();
    await tick();
    const postsDeclined = calls.filter(c => c.startsWith('POST'));
    globalThis.confirm = m => { askedMessages.push(m); return true; };
    gate().querySelector('[data-part="retry-all"]').click();
    await tick();
    result = { initial, collapsedGroups, asked: askedMessages.length, postsDeclined, postsConfirmed: calls.filter(c => c.startsWith('POST')) };
    break;
  }
  case 'empty': {
    routes = Object.fromEntries(Object.keys(names).flatMap(k => [[`GET /projects/${k}/inbox`, () => [200, []]], [`GET /projects/${k}/inbox/answered`, () => [200, []]]]));
    const view = await open();
    const empty = view.querySelector('.empty');
    result = {
      rows: summary(view).length, text: empty?.textContent ?? null, link: empty?.querySelector('a')?.getAttribute('href') ?? null,
      lastCheck: text(view, 'last-check'), barHidden: view.querySelector('.home-bar').hidden,
    };
    break;
  }
  case 'filter': {
    const mk = (id, title, parkReason) => ({ kind: 'parked', id, title, parkReason, createdAt: iso });
    const single = process.argv[4] === 'single';
    routes = {
      'GET /projects/a/inbox': () => [200, [mk(1, 'Fix login', 'gate rejected'), mk(2, 'Docs pass', 'gate rejected'), mk(3, 'Slow query', 'slice 2 failed')]],
      'GET /projects/b/inbox': () => [200, single ? [] : [mk(4, 'Login page', 'gate rejected'), mk(5, 'Cache', 'slice 1 failed')]],
      'GET /projects/c/inbox': () => [200, []],
      ...Object.fromEntries(['a', 'b', 'c'].map(k => [`GET /projects/${k}/inbox/answered`, () => [200, []]])),
    };
    const view = await open();
    const snap = () => ({
      summary: text(view, 'needs-summary'), groups: view.querySelectorAll('[data-part="summary-group"]').map(g => g.textContent),
      ids: view.querySelectorAll('.w-row').map(r => r.dataset.id), labels: view.querySelectorAll('[data-part="group-label"]').map(l => l.textContent),
    });
    const select = view.querySelector('[data-part="project-filter"]');
    const box = view.querySelector('[data-part="search"]');
    const fire = (el, type) => { for (const fn of el.listeners[type] ?? []) fn({ type, target: el }); };
    const initial = snap();
    const selectHidden = select.hidden;
    const options = select.querySelectorAll('option').map(o => o.value);
    if (single) { result = { initial, selectHidden, options }; break; }
    select.value = 'b'; fire(select, 'change');
    const byProject = snap();
    select.value = ''; box.value = 'login'; fire(box, 'input');
    const bySearch = snap();
    box.value = 'nothing like this'; fire(box, 'input');
    const none = { ...snap(), message: text(view, 'no-match') };
    result = { initial, selectHidden, options, byProject, bySearch, none };
    break;
  }
  default: throw new Error('unknown scenario ' + scenario);
}
console.log(JSON.stringify(result));
