// Runs the real Knowledge page modules (wwwroot/js/knowledge*.js) against a small fake DOM and a fake fetch.
// Usage: node kb-harness.mjs <scenario> <js folder>. Prints one JSON object; KnowledgePageTests asserts on it.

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
    this.className = ''; this.value = ''; this.dataset = {}; this.hidden = false; this.disabled = false; this.checked = false; this._html = '';
    const self = this;
    this.classList = {
      add: c => { if (!self.hasClass(c)) self.className = (self.className + ' ' + c).trim(); },
      remove: c => { self.className = self.className.split(/\s+/).filter(x => x && x !== c).join(' '); },
      toggle: (c, on) => { if (on ?? !self.hasClass(c)) self.classList.add(c); else self.classList.remove(c); },
      contains: c => self.hasClass(c),
    };
  }
  hasClass(c) { return this.className.split(/\s+/).includes(c); }
  get textContent() { return this._html ? this._html.replace(/<[^>]+>/g, '') : this.children.map(c => c.textContent).join(''); }
  set textContent(v) { this.replaceChildren(); this._html = ''; this.append(String(v)); }
  get innerHTML() { return this._html; }
  set innerHTML(v) { this.replaceChildren(); this._html = String(v); }
  setAttribute(k, v) { this.attrs[k] = String(v); if (k === 'class') this.className = String(v); if (k.startsWith('data-')) this.dataset[k.slice(5).replace(/-(\w)/g, (_, c) => c.toUpperCase())] = String(v); }
  getAttribute(k) { return k === 'class' ? this.className : (this.attrs[k] ?? null); }
  hasAttribute(k) { return k in this.attrs; }
  removeAttribute(k) { delete this.attrs[k]; }
  addEventListener(type, fn) { (this.listeners[type] ??= []).push(fn); }
  removeEventListener(type, fn) { this.listeners[type] = (this.listeners[type] ?? []).filter(f => f !== fn); }
  focus() { globalThis.document.activeElement = this; }
  append(...items) {
    for (const item of items) {
      if (item instanceof FakeFragment) { const moved = [...item.children]; item.children = []; for (const m of moved) this.append(m); continue; }
      const node = item instanceof FakeNode ? item : new FakeText(item);
      node.remove(); node.parentNode = this; this.children.push(node);
    }
  }
  prepend(...items) { const old = this.children; this.children = []; this.append(...items); for (const o of old) { o.parentNode = this; this.children.push(o); } }
  replaceChildren(...items) { for (const c of this.children) c.parentNode = null; this.children = []; this._html = ''; this.append(...items); }
  replaceWith(node) { const p = this.parentNode; if (!p) return; const i = p.children.indexOf(this); node.remove(); p.children[i] = node; node.parentNode = p; this.parentNode = null; }
  after(node) { const p = this.parentNode; p.children.splice(p.children.indexOf(this) + 1, 0, node); node.parentNode = p; }
  get isConnected() { return true; }
  get firstChild() { return this.children[0] ?? null; }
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
  closest(sel) { for (let n = this; n; n = n.parentNode) if (n.matches?.(sel)) return n; return null; }
  querySelectorAll(sel, out = []) { for (const c of this.children) if (c instanceof FakeElement) { if (c.matches(sel)) out.push(c); c.querySelectorAll(sel, out); } return out; }
  querySelector(sel) { return this.querySelectorAll(sel)[0] ?? null; }
  fire(type, extra = {}) {
    const ev = { type, target: this, currentTarget: this, defaultPrevented: false, preventDefault() { this.defaultPrevented = true; }, stopPropagation() {}, ...extra };
    for (const fn of this.listeners[type] ?? []) fn(ev);
    return ev;
  }
  click() { return this.fire('click'); }
}
class FakeFragment extends FakeElement { constructor() { super('#fragment'); } }

const toasts = new FakeElement('div');
const toastLog = [];
{ const original = toasts.append.bind(toasts); toasts.append = (...items) => { for (const t of items) toastLog.push(t.textContent); original(...items); }; }
const dialog = new FakeElement('dialog');
dialog.showModal = () => { dialog.open = true; };
dialog.close = () => { dialog.open = false; };
globalThis.Node = FakeNode;
globalThis.document = {
  createElement: t => new FakeElement(t),
  createElementNS: (_ns, t) => new FakeElement(t),
  createDocumentFragment: () => new FakeFragment(),
  createTextNode: t => new FakeText(t),
  getElementById: id => (id === 'toasts' ? toasts : id === 'dialog' ? dialog : null),
  activeElement: null,
  hidden: false,
};
const store = new Map();
globalThis.localStorage = { getItem: k => store.get(k) ?? null, setItem: (k, v) => store.set(k, String(v)), removeItem: k => store.delete(k) };
const addresses = [];
globalThis.history = { replaceState: (_s, _t, url) => addresses.push(url), pushState: (_s, _t, url) => addresses.push(url) };
globalThis.location = { hash: '' };
globalThis.addEventListener = () => {};
globalThis.removeEventListener = () => {};
globalThis.setTimeout = (fn) => { fn(); return 0; };
globalThis.clearTimeout = () => {};

// fake fetch: routes keyed by "METHOD path" (path without the /api prefix and without the query) -> handler(url, body)
const calls = [];
let routes = {};
globalThis.fetch = async (url, options = {}) => {
  const method = options.method || 'GET';
  const path = url.replace(/^\/api/, '');
  const body = options.body ? JSON.parse(options.body) : undefined;
  calls.push({ method, path, body });
  const handler = routes[`${method} ${path.split('?')[0]}`];
  const [status, data] = handler ? await handler(path, body) : [404, { error: `no route ${method} ${path}` }];
  return { ok: status >= 200 && status < 300, status, headers: { get: () => null }, text: async () => (data === undefined ? '' : JSON.stringify(data)) };
};
globalThis.performance ??= { now: () => 0 };
const tick = async () => { for (let i = 0; i < 20; i++) await new Promise(r => setImmediate(r)); };

const [, , scenario, srcDir] = process.argv;
const { pathToFileURL } = await import('node:url');
const { resolve } = await import('node:path');
const url = name => pathToFileURL(resolve(srcDir, name)).href;
const kb = await import(url('knowledge.js'));
const kbTree = await import(url('knowledge-tree.js'));

const entry = (path, title, kind, tags = []) => ({ name: path.split('/').pop(), path, type: 'entry', kind, title, tags, children: [] });
const folder = (path, children) => ({ name: path.split('/').pop(), path, type: 'folder', kind: null, title: null, tags: [], children });
const sampleTree = {
  roots: [
    folder('docs/knowledge', [
      entry('docs/knowledge/coding-style.md', 'Coding style', 'rule', ['code', 'style']),
      entry('docs/knowledge/glossary.md', 'Words we use', 'glossary'),
      folder('docs/knowledge/area', [entry('docs/knowledge/area/build.md', 'Build steps', 'rule', ['build'])]),
      entry('docs/knowledge/scratch.md', 'Scratch', 'note'),
    ]),
    folder('docs/adr', [entry('docs/adr/0001-storage.md', 'Store tasks as files', 'adr')]),
  ],
};
const adrItem = { file: '0001-storage.md', number: '0001', title: 'Store tasks as files', status: 'accepted', statusKind: 'accepted', supersededBy: null, date: '2026-11-01' };
const baseRoutes = () => ({
  'GET /projects/demo/kb/tree': () => [200, sampleTree],
  'GET /projects/demo/kb/proposals': () => [200, []],
  'POST /projects/demo/kb/starters': () => [200, { created: [] }],
  // The records of docs/adr are drawn by the Decisions panel (task 832), which reads the decisions endpoints.
  'GET /projects/demo/decisions': () => [200, { path: 'docs/adr', exists: true, items: [adrItem], changed: [] }],
  'GET /projects/demo/decisions/record': () => [200, { ...adrItem, markdown: '# 0001. Store tasks as files\n', version: 'a1', missingHeadings: [], linkedFrom: [], linksTo: [] }],
});
const rowsOf = box => box.querySelectorAll('.tree-row');
const part = (el, name) => el.querySelector(`[data-part="${name}"]`);
async function page(rest = []) {
  const view = new FakeElement('main');
  await kb.render({ view, key: 'demo', rest, project: { key: 'demo' } });
  await tick();
  return view;
}

let result;
// A fixed today: 6 Dec 2026, local noon. Only the no-argument Date is replaced. Returns the undo.
function fixToday() {
  const RealDate = Date;
  globalThis.Date = class extends RealDate {
    constructor(...a) { if (a.length) super(...a); else super(2026, 11, 6, 12, 0, 0); }
  };
  return () => { globalThis.Date = RealDate; };
}

switch (scenario) {
  case 'tree': {
    routes = baseRoutes();
    const view = await page();
    const tree = part(view, 'kb-tree');
    const rows = rowsOf(tree);
    result = {
      layout: view.querySelector('[data-page="knowledge"]').className,
      count: part(view, 'kb-count').textContent,
      rows: rows.map(r => (r.hasClass('tree-group') ? 'G:' : 'E:') + r.querySelector('.tree-title').textContent),
      groupCounts: rows.filter(r => r.hasClass('tree-group')).map(r => r.querySelector('.tree-count').textContent),
      tags: rows.filter(r => r.dataset.path === 'docs/knowledge/coding-style.md').map(r => r.querySelectorAll('.tree-tag').map(t => t.textContent))[0],
      role: tree.getAttribute('role'),
      proposalsShown: part(view, 'kb-proposals-view') !== null,
      proposalsPressed: part(view, 'kb-proposals-btn').getAttribute('aria-pressed'),
    };
    break;
  }
  case 'waiting': {
    routes = baseRoutes();
    const empty = await page();
    const none = { label: part(empty, 'kb-proposals-btn').textContent, countHidden: part(empty, 'kb-proposals-count').hidden, barHidden: part(empty, 'kb-waiting').hidden,
      pane: part(empty, 'kb-proposals').textContent };
    routes = { ...baseRoutes(), 'GET /projects/demo/kb/proposals': () => [200, [1, 2, 3].map(id => ({ id, kind: 'NewEntry', targetPath: `docs/knowledge/n${id}.md`, content: '# N', reason: '', sourceTaskIds: ['5'], createdAt: '2026-12-01T00:00:00Z' }))] };
    const full = await page();
    const three = { count: part(full, 'kb-proposals-count').textContent, bar: part(full, 'kb-waiting').textContent, barHidden: part(full, 'kb-waiting').hidden };
    result = { none, three };
    break;
  }
  case 'proposal-preview': {
    const diff = ['@@ -1,2 +1,3 @@', ' # Style', '-old', '+new item', '+second item'].join('\n');
    const broken = ['@@ -9,2 +9,3 @@', ' ctx', '-gone', '+kept line'].join('\n');
    const items = [
      { id: 1, kind: 'ChangeEntry', targetPath: 'docs/knowledge/a.md', diff, content: diff, result: '---\ntitle: A\n---\n# Style\n\n- new item\n- second item\n', reason: 'r', sourceTaskIds: [], createdAt: '2026-12-01T00:00:00Z' },
      { id: 2, kind: 'ChangeEntry', targetPath: 'docs/knowledge/b.md', diff, content: diff, result: '# B\n\n- one\n', reason: 'r', sourceTaskIds: [], createdAt: '2026-12-01T00:00:00Z' },
      { id: 3, kind: 'ChangeEntry', targetPath: 'docs/knowledge/c.md', diff: broken, content: broken, cannotApply: 'Hunk 1 does not apply.', malformed: false, result: null, reason: 'r', sourceTaskIds: [], createdAt: '2026-12-01T00:00:00Z' },
      { id: 4, kind: 'ChangeEntry', targetPath: 'docs/knowledge/d.md', diff: 'garbage\n+only added', content: 'garbage\n+only added', needsRewrite: true, malformed: true, rewriteReason: 'The diff is malformed.', result: null, reason: 'r', sourceTaskIds: [], createdAt: '2026-12-01T00:00:00Z' },
      { id: 5, kind: 'NewEntry', targetPath: 'docs/knowledge/e.md', content: '---\ntitle: E\n---\n# Fresh\n\n- a\n', reason: 'r', sourceTaskIds: [], createdAt: '2026-12-01T00:00:00Z' },
    ];
    routes = { ...baseRoutes(), 'GET /projects/demo/kb/proposals': () => [200, items] };
    const view = await page();
    const cards = () => part(view, 'kb-proposals').querySelectorAll('section');
    const toggle = i => cards()[i].querySelector('[data-part="kb-prop-toggle"]');
    const state = () => cards().map(c => c.querySelector('[data-part="kb-prop-toggle"]').getAttribute('aria-expanded'));
    const onLoad = state();
    const opened = [];
    for (const i of [1, 2, 3, 4]) { toggle(i).click(); opened.push({ open: state()[i], lines: cards()[i].querySelectorAll('.ln').length, text: cards()[i].querySelector('pre')?.textContent ?? null }); }
    toggle(0).click();
    const first = cards()[0].querySelector('pre').textContent;
    cards()[0].querySelector('[data-part="kb-view-result"]').click();
    const resultHtml = cards()[0].querySelector('[data-part="kb-result"]').innerHTML;
    const hasPre = cards()[0].querySelector('pre') !== null;
    cards()[0].querySelector('[data-part="kb-view-changes"]').click();
    const back = cards()[0].querySelector('pre') !== null;
    toggle(2).click();
    const broken3 = { note: cards()[2].querySelector('[data-part="kb-broken-note"]')?.textContent ?? null, tabs: cards()[2].querySelector('[data-part="kb-view-result"]') !== null, reject: cards()[2].querySelector('[data-part="kb-reject"]') !== null, accept: cards()[2].querySelector('[data-part="kb-accept"]') !== null };
    toggle(3).click();
    const malformed = { note: cards()[3].querySelector('[data-part="kb-broken-note"]')?.textContent ?? null, reject: cards()[3].querySelector('[data-part="kb-reject"]') !== null };
    toggle(4).click();
    const fresh = { tabs: cards()[4].querySelector('[data-part="kb-view-changes"]') !== null, html: cards()[4].querySelector('[data-part="kb-result"]').innerHTML };
    result = { onLoad, opened, first, resultHtml, hasPre, back, broken3, malformed, fresh };
    break;
  }
  case 'proposals': {
    let finishSave = null;
    const long = ['@@ -1,3 +1,20 @@', ' keep', '-old line', ...Array.from({ length: 17 }, (_, i) => `+new ${i}`)].join('\n');
    let items = [
      { id: 1, kind: 'ChangeEntry', targetPath: 'docs/knowledge/coding-style.md', diff: long, reason: 'Task 9 changed the style.', sourceTaskIds: ['9'], createdAt: '2026-12-01T00:00:00Z' },
      { id: 2, kind: 'NewEntry', targetPath: 'docs/knowledge/release.md', content: '---\ntitle: "Release checklist"\nkind: rule\n---\n# Release', reason: 'Nothing said how to release.', sourceTaskIds: ['10', '11'], createdAt: '2026-12-01T00:00:00Z' },
      { id: 3, kind: 'NewEntry', targetPath: 'docs/adr/0009-x.md', content: '# X', reason: 'r', needsRewrite: true, rewriteReason: 'It names files the branch does not have.', sourceTaskIds: [], createdAt: '2026-12-01T00:00:00Z' },
    ];
    routes = {
      ...baseRoutes(),
      'GET /projects/demo/kb/proposals': () => [200, items],
      // The save waits until the test lets it go, so the page can be read while it runs.
      'POST /projects/demo/kb/proposals/1/accept': () => new Promise(r => { finishSave = () => { items = items.filter(x => x.id !== 1); r([200, { update: { mode: 'working-tree' } }]); }; }),
    };
    const view = await page();
    const cards = () => part(view, 'kb-proposals').querySelectorAll('section');
    const first = cards().map(c => ({
      title: c.querySelector('.kb-prop-title').textContent,
      open: c.querySelector('[data-part="kb-prop-toggle"]').getAttribute('aria-expanded'),
      diffLines: c.querySelectorAll('.ln').length,
      accept: c.querySelector('[data-part="kb-accept"]') !== null,
      acceptClass: c.querySelector('[data-part="kb-accept"]')?.className ?? null,
      rejectClass: c.querySelector('[data-part="kb-reject"]').className,
      why: c.querySelector('.kb-nb-why')?.textContent ?? null,
      meta: c.querySelector('.kb-prop-meta').textContent,
    }));
    part(view, 'kb-show-all').click();
    const allLines = cards()[0].querySelectorAll('.ln').length;
    cards()[1].querySelector('[data-part="kb-prop-toggle"]').click();
    const switched = cards().map(c => c.querySelector('[data-part="kb-prop-toggle"]').getAttribute('aria-expanded'));
    cards()[1].querySelector('[data-part="kb-prop-toggle"]').click();
    const closedAll = cards().map(c => c.querySelector('[data-part="kb-prop-toggle"]').getAttribute('aria-expanded'));
    // open the first again and accept it: the next one opens and the counts follow
    cards()[0].querySelector('[data-part="kb-prop-toggle"]').click();
    cards()[0].querySelector('[data-part="kb-accept"]').click();
    await tick();
    const saving = {
      busy: cards()[0].getAttribute('aria-busy'),
      status: cards()[0].querySelector('[data-part="kb-prop-busy"]')?.textContent ?? null,
      acceptGone: cards()[0].querySelector('[data-part="kb-accept"]') === null,
      othersDisabled: cards().slice(1).flatMap(c => c.querySelectorAll('button.bt')).map(b => b.disabled),
    };
    finishSave();
    await tick();
    const afterAccept = { titles: cards().map(c => c.querySelector('.kb-prop-title').textContent), open: cards().map(c => c.querySelector('[data-part="kb-prop-toggle"]').getAttribute('aria-expanded')),
      count: part(view, 'kb-proposals-count').textContent, bar: part(view, 'kb-waiting').textContent };
    result = { first, allLines, switched, closedAll, saving, afterAccept };
    break;
  }
  case 'stale': {
    routes = { ...baseRoutes(), 'GET /projects/demo/kb/proposals': () => [200, [
      { id: 4, kind: 'ChangeEntry', targetPath: 'docs/knowledge/coding-style.md', diff: '@@ -1,1 +1,1 @@\n-a\n+b', reason: 'r', cannotApply: 'The diff does not apply: hunk 1 does not match the file.', sourceTaskIds: [], createdAt: '2026-12-01T00:00:00Z' },
    ]] };
    const view = await page();
    const c = part(view, 'kb-proposals').querySelector('section');
    result = {
      title: c.querySelector('.kb-prop-title').textContent,
      why: c.querySelector('[data-part="kb-cannot-apply"]')?.textContent ?? null,
      accept: c.querySelector('[data-part="kb-accept"]') !== null,
      reject: c.querySelector('[data-part="kb-reject"]') !== null,
      rejectClass: c.querySelector('[data-part="kb-reject"]').className,
      newClass: part(view, 'kb-new').className,
      skillClass: part(view, 'kb-add-skill').className,
    };
    break;
  }
  case 'pending': {
    const pending = { number: 175, url: 'https://example.com/pr/175', branch: 'kb/updates', files: [{ state: 'modified', path: 'docs/knowledge/coding-style.md' }, { state: 'added', path: 'docs/knowledge/new.md' }] };
    routes = {
      ...baseRoutes(),
      'GET /projects/demo/kb/tree': () => [200, { ...sampleTree, pending }],
      'GET /projects/demo/kb/entry': p => [200, { path: decodeURIComponent(p.split('path=')[1]), title: 'Coding style', kind: 'rule', tags: [], sources: [], roles: [], markdown: 'x', linksTo: [], linkedFrom: [], version: 'v' }],
    };
    const view = await page(['docs/knowledge/coding-style.md']);
    const btnEl = part(view, 'kb-pending-btn');
    const listHidden = part(view, 'kb-pending-box').hidden;
    btnEl.click();
    const dot = rowsOf(part(view, 'kb-tree')).find(r => r.dataset.path === 'docs/knowledge/coding-style.md').querySelector('[data-part="kb-pending-tag"]');
    const bar = part(view, 'kb-pending-bar');
    result = {
      button: btnEl.textContent, listHidden, listShown: part(view, 'kb-pending-box').hidden === false, expanded: btnEl.getAttribute('aria-expanded'),
      files: part(view, 'kb-pending-box').querySelectorAll('li').map(l => l.textContent),
      dot: dot?.getAttribute('title') ?? null,
      bar: bar?.textContent ?? null, barLink: bar?.querySelector('a')?.getAttribute('href') ?? null,
    };
    break;
  }
  case 'select': {
    routes = baseRoutes();
    const view = await page();
    const tree = part(view, 'kb-tree');
    rowsOf(tree).find(r => r.dataset.path === 'docs/knowledge/area/build.md').click();
    await tick();
    const selected = rowsOf(tree).filter(r => r.hasClass('selected')).map(r => r.dataset.path);
    const ariaSelected = rowsOf(tree).filter(r => r.getAttribute('aria-selected') === 'true').map(r => r.dataset.path);
    // collapse the Notes group, then render a new page: the closed group is remembered
    rowsOf(tree).find(r => r.dataset.kind === 'note').click();
    const afterCollapse = rowsOf(tree).length;
    const again = await page();
    const remembered = rowsOf(part(again, 'kb-tree')).length;
    // back to proposals
    part(view, 'kb-proposals-btn').click();
    await tick();
    result = { selected, ariaSelected, address: addresses[0], afterCollapse, remembered, proposalsAddress: addresses.at(-1), noneSelected: rowsOf(tree).filter(r => r.hasClass('selected')).length };
    break;
  }
  case 'route': {
    routes = baseRoutes();
    const view = await page([encodeURIComponent('docs/adr/0001-storage.md')].map(decodeURIComponent));
    result = {
      selected: rowsOf(part(view, 'kb-tree')).filter(r => r.hasClass('selected')).map(r => r.dataset.path),
      href: kb.entryHref('demo', 'docs/adr/0001-storage.md'),
      fromRest: [kb.pathFromRest([]), kb.pathFromRest(['proposals']), kb.pathFromRest(['docs', 'knowledge', 'a.md']), kb.pathFromRest(['docs/knowledge/a.md'])],
    };
    break;
  }
  case 'empty': {
    routes = { ...baseRoutes(), 'GET /projects/demo/kb/tree': () => [200, { roots: [folder('docs/knowledge', [])] }] };
    const view = await page();
    result = { count: part(view, 'kb-count').textContent, empty: part(view, 'kb-tree').querySelector('.empty')?.textContent ?? '' };
    break;
  }
  case 'reader': {
    fixToday(); // the entry below must not become "not reviewed" as the real date moves on
    const reader = await import(url('knowledge-reader.js'));
    const entries = {
      'docs/knowledge/coding-style.md': {
        path: 'docs/knowledge/coding-style.md', title: 'Coding style', kind: 'rule', tags: ['code', 'style'], status: 'active', updated: '2026-11-01',
        reviewed: null, sources: ['12'], always: true, roles: [], hasFrontMatter: true, version: 'v1',
        markdown: '# Coding style\n\nSee [build](area/build.md), [gone](nope.md) and [site](https://example.com).\n\n<b>raw</b>\n\n| Case | Result |\n|---|---|\n| a | `b` |',
        linksTo: [{ path: 'docs/knowledge/area/build.md', title: 'Build steps', kind: 'rule' }],
        linkedFrom: [],
      },
      'docs/knowledge/area/build.md': {
        path: 'docs/knowledge/area/build.md', title: 'Build steps', kind: 'rule', tags: ['build'], sources: [], roles: [], hasFrontMatter: true, version: 'v2',
        markdown: 'Run the build.', linksTo: [], linkedFrom: [{ path: 'docs/knowledge/coding-style.md', title: 'Coding style', kind: 'rule' }],
      },
    };
    routes = { ...baseRoutes(), 'GET /projects/demo/kb/entry': p => { const path = decodeURIComponent(p.split('path=')[1]); return entries[path] ? [200, entries[path]] : [404, { error: 'There is no knowledge entry.' }]; } };
    const view = await page(['docs/knowledge/coding-style.md']);
    const art = part(view, 'kb-reader');
    const html = part(view, 'kb-body').innerHTML;
    const first = {
      title: art.querySelector('h1').textContent,
      kind: part(art, 'kb-kind').textContent,
      tags: art.querySelectorAll('[data-part="kb-tag"]').map(t => t.textContent),
      facts: art.querySelectorAll('[data-fact]').map(d => d.dataset.fact),
      factsText: part(art, 'kb-facts').textContent,
      sources: art.querySelector('.kb-sources')?.textContent,
      table: html.includes('<table><thead><tr><th>Case</th><th>Result</th></tr></thead><tbody><tr><td>a</td><td><code>b</code></td></tr></tbody></table>'),
      noBar: art.querySelector('.kb-nb') === null,
      linksTo: part(art, 'kb-links-to').querySelectorAll('a').map(a => a.textContent),
      linkedFromEmpty: part(art, 'kb-linked-from').textContent,
      proposalsGone: part(view, 'kb-proposals-view') === null,
      escaped: html.includes('&lt;b&gt;raw&lt;/b&gt;') && !html.includes('<b>'),
      internalLink: html.includes('href="#/p/demo/knowledge/docs%2Fknowledge%2Farea%2Fbuild.md"'),
      missingStaysText: html.includes('[gone](nope.md)'),
    };
    part(art, 'kb-links-to').querySelector('a').fire('click');
    await tick();
    const second = { title: part(view, 'kb-reader').querySelector('h1').textContent, address: addresses.at(-1),
      selected: rowsOf(part(view, 'kb-tree')).filter(r => r.hasClass('selected')).map(r => r.dataset.path) };
    rowsOf(part(view, 'kb-tree')).find(r => r.dataset.path === 'docs/knowledge/glossary.md').click();
    await tick();
    const missing = part(view, 'kb-right').textContent;
    result = {
      first, second, missing,
      resolve: [
        reader.resolveLink('docs/knowledge/a.md', 'b.md'), reader.resolveLink('docs/knowledge/sub/a.md', '../b.md#part'),
        reader.resolveLink('docs/knowledge/a.md', 'https://x/b.md'), reader.resolveLink('a.md', '../../b.md'),
        reader.resolveLink('docs/knowledge/a.md', 'img.png'), reader.resolveLink('docs/knowledge/a.md', 'my%20note.md'),
      ].map(x => x ?? '(none)'),
      address: reader.pathOfAddress('demo', '#/p/demo/knowledge/docs%2Fknowledge%2Fa.md'),
    };
    break;
  }
  case 'editor': {
    const ed = await import(url('knowledge-editor.js'));
    let current = {
      path: 'docs/knowledge/coding-style.md', title: 'Coding style', kind: 'rule', tags: ['code', 'style'], status: 'active', updated: '2026-11-01',
      reviewed: null, sources: ['12'], always: false, roles: [], hasFrontMatter: true, version: 'v1', markdown: 'Old text.', linksTo: [], linkedFrom: [],
    };
    const adr = { path: 'docs/adr/0001-storage.md', title: 'Store tasks as files', kind: 'adr', tags: [], sources: [], roles: [], version: 'a1', markdown: 'x', linksTo: [], linkedFrom: [] };
    let conflict = false;
    const created = [];
    routes = {
      ...baseRoutes(),
      'GET /projects/demo/kb/entry': p => {
        const path = decodeURIComponent(p.split('path=')[1]);
        if (path === current.path) return [200, current];
        if (path === adr.path) return [200, adr];
        const made = created.find(c => c.path === path);
        return made ? [200, made] : [404, { error: 'There is no knowledge entry.' }];
      },
      'PUT /projects/demo/kb/entry': (_p, b) => {
        if (conflict) return [409, { error: 'The entry changed since it was loaded. Reload it and try again.' }];
        current = { ...current, ...b, version: 'v2' };
        return [200, current];
      },
      'POST /projects/demo/kb/entry': (_p, b) => { const e = { ...b, version: 'n1', linksTo: [], linkedFrom: [], hasFrontMatter: true }; created.push(e); return [201, e]; },
    };
    const view = await page(['docs/knowledge/coding-style.md']);
    const field = name => part(view, 'kb-editor').querySelector(`[data-field="${name}"]`);
    const type = (name, value) => { const el = field(name); el.value = value; el.fire('input'); };
    const dialogButtons = () => dialog.querySelectorAll('button');
    part(view, 'kb-edit').click();
    await tick();
    const loaded = { title: field('title').value, kind: field('kind').value, tags: field('tags').value, markdown: field('markdown').value,
      pathReadOnly: field('path').readOnly, state: part(view, 'kb-unsaved').textContent };
    type('title', 'Coding style rules');
    type('markdown', 'New text.');
    const dirtyState = part(view, 'kb-unsaved').textContent;
    // picking another row with unsaved edits asks first; Cancel keeps the editor
    rowsOf(part(view, 'kb-tree')).find(r => r.dataset.path === 'docs/knowledge/area/build.md').click();
    await tick();
    const askedOnLeave = dialog.open === true && dialog.textContent.includes('Discard the changes?');
    dialogButtons()[0].click();
    await tick();
    const keptEditor = part(view, 'kb-editor') !== null && field('title').value === 'Coding style rules';
    // a conflict keeps the text and says so
    conflict = true;
    part(view, 'kb-editor').fire('submit');
    await tick();
    const conflictText = part(view, 'kb-edit-error').textContent;
    const conflictKept = field('markdown').value === 'New text.' && part(view, 'kb-edit-error').hidden === false;
    conflict = false;
    part(view, 'kb-editor').fire('submit');
    await tick();
    const put = calls.filter(c => c.method === 'PUT').at(-1).body;
    const afterSave = { reader: part(view, 'kb-reader') !== null, title: part(view, 'kb-reader')?.querySelector('h1').textContent, toast: toasts.textContent };
    // new entry: the file name follows the title; Discard with changes asks first
    part(view, 'kb-new').click();
    await tick();
    const newTitle = part(view, 'kb-editor').querySelector('h1').textContent;
    const newState = part(view, 'kb-unsaved').textContent;
    type('title', 'Release checklist');
    const slug = field('path').value;
    type('tags', 'release, ops');
    part(view, 'kb-discard').click();
    await tick();
    const askedOnDiscard = dialog.open === true;
    dialogButtons()[0].click();
    await tick();
    part(view, 'kb-editor').fire('submit');
    await tick();
    const post = calls.filter(c => c.method === 'POST').at(-1).body;
    const afterCreate = { reader: part(view, 'kb-reader')?.querySelector('h1').textContent, address: addresses.at(-1) };
    // decision records in docs/adr are read only
    rowsOf(part(view, 'kb-tree')).find(r => r.dataset.path === 'docs/adr/0001-storage.md').click();
    await tick();
    const adrEditDisabled = part(view, 'kb-edit') === null && part(view, 'dec-edit') !== null; // 832: a record has the Decisions reader, with its own Edit
    result = {
      loaded, dirtyState, askedOnLeave, keptEditor, conflictText, conflictKept, put, afterSave,
      newTitle, newState, slug, askedOnDiscard, post, afterCreate, adrEditDisabled,
      slugs: [ed.slugPath('Héllo, World! 2'), ed.slugPath('   '), ed.isEditable('docs/knowledge/a.md'), ed.isEditable('docs/adr/a.md')].map(String),
    };
    break;
  }
  case 'delete': {
    const style = {
      path: 'docs/knowledge/coding-style.md', title: 'Coding style', kind: 'rule', tags: [], sources: [], roles: [], version: 'v7', markdown: 'x', linksTo: [],
      linkedFrom: [{ path: 'docs/knowledge/area/build.md', title: 'Build steps', kind: 'rule' }, { path: 'docs/knowledge/scratch.md', title: '', kind: 'note' }],
    };
    const lonely = { path: 'docs/knowledge/glossary.md', title: 'Words we use', kind: 'glossary', tags: [], sources: [], roles: [], version: 'g1', markdown: 'x', linksTo: [], linkedFrom: [] };
    const adr = { path: 'docs/adr/0001-storage.md', title: 'Store tasks as files', kind: 'adr', tags: [], sources: [], roles: [], version: 'a1', markdown: 'x', linksTo: [], linkedFrom: [] };
    const byPath = { [style.path]: style, [lonely.path]: lonely, [adr.path]: adr };
    let failDelete = true;
    routes = {
      ...baseRoutes(),
      'GET /projects/demo/kb/entry': p => [200, byPath[decodeURIComponent(p.split('path=')[1])]],
      'DELETE /projects/demo/kb/entry': () => (failDelete
        ? [409, { error: 'The entry changed since it was loaded. Reload it and try again.' }]
        : [200, { deleted: true, path: style.path }]),
    };
    const deletes = () => calls.filter(c => c.method === 'DELETE').map(c => c.path);
    const treeCalls = () => calls.filter(c => c.method === 'GET' && c.path === '/projects/demo/kb/tree').length;
    const dialogButtons = () => dialog.querySelectorAll('button');
    // the fake setTimeout removes a toast at once, so keep a log of the ones shown
    const shownToasts = [];
    const appendToast = toasts.append.bind(toasts);
    toasts.append = (...items) => { for (const t of items) shownToasts.push({ text: t.textContent, bad: t.hasClass?.('bad') === true }); appendToast(...items); };
    const view = await page([adr.path]);
    const adrHasDelete = part(view, 'kb-delete') !== null;
    // an entry nothing links to says so
    await page([lonely.path]).then(async v => { part(v, 'kb-delete').click(); await tick(); });
    const lonelyText = dialog.textContent;
    dialogButtons()[0].click();
    await tick();
    // an entry with links: the dialog names it and lists what links to it; Cancel sends nothing
    const v2 = await page([style.path]);
    const nextToEdit = part(v2, 'kb-delete').parentNode === part(v2, 'kb-edit').parentNode;
    const deleteClass = part(v2, 'kb-delete').className;
    part(v2, 'kb-delete').click();
    await tick();
    const asked = { open: dialog.open === true, text: dialog.textContent, links: dialog.querySelectorAll('li').map(l => l.textContent),
      confirmClass: dialogButtons()[1].className };
    dialogButtons()[0].click();
    await tick();
    const afterCancel = { deletes: deletes().length, open: part(v2, 'kb-reader')?.dataset.path };
    // a failed DELETE shows the error and keeps the entry
    part(v2, 'kb-delete').click();
    await tick();
    dialogButtons()[1].click();
    await tick();
    const afterFail = { deletes: deletes(), open: part(v2, 'kb-reader')?.dataset.path, toast: shownToasts.at(-1)?.text, bad: shownToasts.at(-1)?.bad };
    // a confirmed DELETE removes it, reloads the tree and goes back to the proposals
    failDelete = false;
    const treesBefore = treeCalls();
    part(v2, 'kb-delete').click();
    await tick();
    dialogButtons()[1].click();
    await tick();
    const afterDelete = { deletes: deletes(), toast: shownToasts.at(-1)?.text, treeReloaded: treeCalls() > treesBefore,
      reader: part(v2, 'kb-reader') !== null, proposals: part(v2, 'kb-proposals-view') !== null, address: addresses.at(-1) };
    result = { adrHasDelete, lonelyText, nextToEdit, deleteClass, asked, afterCancel, afterFail, afterDelete };
    break;
  }
  case 'search': {
    const s = await import(url('knowledge-search.js'));
    routes = {
      ...baseRoutes(),
      'GET /projects/demo/kb/search': p => {
        const q = decodeURIComponent(p.split('q=')[1]);
        if (q === 'broken') return [500, { error: 'The search failed.' }];
        if (q === 'none') return [200, { query: q, results: [] }];
        return [200, { query: q, results: [
          { path: 'docs/knowledge/area/build.md', title: 'Build steps', kind: 'rule', tags: ['build'], heading: 'Release', snippet: [{ text: 'run the ', match: false }, { text: 'build', match: true }, { text: ' then [link](a.md) ', match: false }, { text: 'test', match: true }, { text: ' <b>x</b>', match: false }], matches: 2 },
          { path: 'docs/knowledge/glossary.md', title: 'Words we use', kind: 'glossary', tags: [], heading: 'Words we use', snippet: [{ text: 'a ', match: false }, { text: 'build', match: true }, { text: ' is', match: false }], matches: 1 },
        ] }];
      },
      'GET /projects/demo/kb/entry': p => [200, { path: decodeURIComponent(p.split('path=')[1]), title: 'Opened', kind: 'rule', tags: [], sources: [], roles: [], markdown: '', linksTo: [], linkedFrom: [], version: 'v' }],
    };
    const view = await page();
    const input = part(view, 'kb-search');
    const typeQuery = async q => { input.value = q; input.fire('input'); await tick(); };
    await typeQuery('build');
    const hits = part(view, 'kb-hits').querySelectorAll('button');
    const shown = {
      treeHidden: part(view, 'kb-tree').hidden, resultsHidden: part(view, 'kb-search-results').hidden,
      status: part(view, 'kb-search-status').textContent,
      titles: hits.map(b => b.querySelector('.kb-hit-title').textContent),
      kinds: hits.map(b => b.querySelector('.kb-hit-kind').textContent),
      headings: hits.map(b => b.querySelector('.kb-hit-heading')?.textContent ?? '(none)'),
      marks: hits[0].querySelectorAll('mark').map(m => m.textContent),
      snippetText: hits[0].querySelector('.kb-hit-snippet').textContent,
      asked: calls.filter(c => c.path.startsWith('/projects/demo/kb/search')).map(c => c.path),
    };
    hits[0].click();
    await tick();
    const opened = { title: part(view, 'kb-reader')?.querySelector('h1').textContent, address: addresses.at(-1) };
    await typeQuery('none');
    const nothing = part(view, 'kb-search-status').textContent;
    await typeQuery('broken');
    const failed = part(view, 'kb-search-status').textContent;
    input.fire('keydown', { key: 'Escape' });
    await tick();
    result = {
      shown, opened, nothing, failed,
      cleared: { value: input.value, treeHidden: part(view, 'kb-tree').hidden, resultsHidden: part(view, 'kb-search-results').hidden },
      plain: s.snippetParts('just text'),
      parts: s.bracketParts('a [b] c [] [d]').map(x => (typeof x === 'string' ? x : `<${x.tagName}>${x.textContent}`)),
    };
    break;
  }
  case 'phone': {
    // 375px wide: both the phone (640px) and the one column (900px) queries match
    globalThis.matchMedia = q => ({ matches: /max-width: (640|900)px/.test(q) });
    routes = { ...baseRoutes(), 'GET /projects/demo/kb/entry': p => [200, { path: decodeURIComponent(p.split('path=')[1]), title: 'Build steps', kind: 'rule', tags: [], sources: [], roles: [], markdown: 'x', linksTo: [], linkedFrom: [], version: 'v' }] };
    const view = await page();
    const layout = view.querySelector('[data-page="knowledge"]');
    const screen = () => layout.getAttribute('data-screen');
    const first = screen();
    const back = part(view, 'kb-back');
    const backInRight = back.parentNode === part(view, 'kb-right');
    rowsOf(part(view, 'kb-tree')).find(r => r.dataset.path === 'docs/knowledge/area/build.md').click();
    await tick();
    const opened = { screen: screen(), reader: part(view, 'kb-reader') !== null, focus: document.activeElement === back, announce: part(view, 'kb-announce').textContent };
    back.click();
    await tick();
    const afterBack = { screen: screen(), focusPath: document.activeElement?.dataset?.path ?? null, readerKept: part(view, 'kb-reader') !== null };
    part(view, 'kb-proposals-btn').click();
    await tick();
    const proposals = screen();
    back.click();
    part(view, 'kb-new').click();
    await tick();
    const newEntry = screen();
    const routed = (await page(['docs/knowledge/area/build.md'])).querySelector('[data-page="knowledge"]').getAttribute('data-screen');
    // Opened from a search hit: the tree is hidden, so Back returns focus to that hit, not to a hidden tree row.
    routes['GET /projects/demo/kb/search'] = () => [200, { query: 'build', results: [{ path: 'docs/knowledge/area/build.md', title: 'Build steps', kind: 'rule', tags: [], heading: 'Build steps', snippet: [{ text: 'build', match: true }], matches: 1 }] }];
    const sview = await page();
    const sback = part(sview, 'kb-back');
    const sinput = part(sview, 'kb-search');
    sinput.value = 'build';
    sinput.fire('input');
    await tick();
    const hit = part(sview, 'kb-hits').querySelectorAll('.kb-hit')[0];
    const treeHiddenInSearch = part(sview, 'kb-tree').hidden === true;
    hit.click();
    await tick();
    sback.click();
    await tick();
    const fromSearch = { treeHiddenInSearch, onHit: document.activeElement === hit, screen: sview.querySelector('[data-page="knowledge"]').getAttribute('data-screen') };
    // No visible match for the open entry (a different query): focus falls back to the search box.
    sinput.value = 'other';
    routes['GET /projects/demo/kb/search'] = () => [200, { query: 'other', results: [] }];
    sinput.fire('input');
    await tick();
    sback.click();
    const fallback = document.activeElement === sinput;
    result = { first, backInRight, backLabel: back.getAttribute('aria-label'), opened, afterBack, proposals, newEntry, routed, fromSearch, fallback };
    break;
  }
  case 'announce': {
    const path = 'docs/knowledge/coding-style.md';
    let entry = { path, title: 'Coding style', kind: 'rule', tags: [], sources: [], roles: [], markdown: 'x', linksTo: [], linkedFrom: [], hasFrontMatter: true, version: 'v1' };
    let failPut = true; let failDelete = true;
    routes = {
      ...baseRoutes(),
      'GET /projects/demo/kb/entry': () => [200, entry],
      'PUT /projects/demo/kb/entry': (_p, b) => (failPut ? [409, { error: 'The entry changed since it was loaded.' }] : [200, (entry = { ...entry, ...b, version: 'v2' })]),
      'DELETE /projects/demo/kb/entry': () => (failDelete ? [409, { error: 'The entry changed since it was loaded.' }] : [200, { deleted: true, path }]),
    };
    const dialogButtons = () => dialog.querySelectorAll('button');
    const view = await page([path]);
    const say = () => part(view, 'kb-announce').textContent;
    part(view, 'kb-edit').click();
    await tick();
    part(view, 'kb-editor').fire('submit');
    await tick();
    const saveFailed = say();
    failPut = false;
    part(view, 'kb-editor').fire('submit');
    await tick();
    const saved = say();
    part(view, 'kb-delete').click();
    await tick();
    dialogButtons()[1].click();
    await tick();
    const deleteFailed = say();
    failDelete = false;
    part(view, 'kb-delete').click();
    await tick();
    dialogButtons()[1].click();
    await tick();
    const a = part(view, 'kb-announce');
    result = { role: a.getAttribute('role'), live: a.getAttribute('aria-live'), saveFailed, saved, deleteFailed, deleted: say() };
    break;
  }
  case 'aria': {
    routes = { ...baseRoutes(), 'GET /projects/demo/kb/entry': p => [200, { path: decodeURIComponent(p.split('path=')[1]), title: 'Coding style', kind: 'rule', tags: [], sources: [], roles: [], markdown: 'x', linksTo: [], linkedFrom: [], version: 'v' }] };
    const home = await page();
    const proposalsView = part(home, 'kb-proposals-view');
    const view = await page(['docs/knowledge/coding-style.md']);
    const tree = part(view, 'kb-tree');
    const rows = rowsOf(tree);
    const search = part(view, 'kb-search').parentNode;
    const regions = {
      left: [part(view, 'kb-left').getAttribute('role'), part(view, 'kb-left').getAttribute('aria-label')],
      right: [part(view, 'kb-right').getAttribute('role'), part(view, 'kb-right').getAttribute('aria-label')],
      search: [search.getAttribute('role'), search.getAttribute('aria-label')],
      results: [part(view, 'kb-search-results').getAttribute('role'), part(view, 'kb-search-results').getAttribute('aria-label')],
      tree: [tree.getAttribute('role'), tree.getAttribute('aria-label')],
      reader: [part(view, 'kb-reader').getAttribute('aria-label')],
      proposals: [proposalsView.getAttribute('role'), proposalsView.getAttribute('aria-label')],
    };
    const groups = rows.filter(r => r.hasClass('tree-group'));
    const entries = rows.filter(r => r.hasClass('tree-entry'));
    const treeAttrs = {
      groupsExpanded: groups.every(g => g.getAttribute('aria-expanded') === 'true' || g.getAttribute('aria-expanded') === 'false'),
      groupLevel: groups.every(g => g.getAttribute('aria-level') === '1'),
      entriesSelected: entries.every(e => e.getAttribute('aria-selected') === 'true' || e.getAttribute('aria-selected') === 'false'),
      entryLevel: entries.every(e => e.getAttribute('aria-level') === '2'),
      current: entries.filter(e => e.getAttribute('aria-current') === 'page').map(e => e.dataset.path),
      groupHasSelected: groups.some(g => g.hasAttribute('aria-selected')),
    };
    const announce = part(view, 'kb-announce');
    const announced = { role: announce.getAttribute('role'), live: announce.getAttribute('aria-live'), text: announce.textContent };
    // tab order: every focusable element in document order, named by its part
    const focusables = root => {
      const out = [];
      const walk = el => {
        for (const c of el.children) {
          if (!(c instanceof FakeElement) || c.hidden) continue;
          if (['BUTTON', 'INPUT', 'TEXTAREA', 'SELECT', 'A'].includes(c.tagName) || c.getAttribute('tabindex') === '0') {
            out.push(c.dataset.part || c.dataset.field || (c.hasClass('tree-row') ? 'tree-row' : c.tagName.toLowerCase()));
          }
          walk(c);
        }
      };
      walk(root);
      return out;
    };
    const readOrder = focusables(view);
    part(view, 'kb-edit').click();
    await tick();
    const editOrder = focusables(view);
    const editorLabel = part(view, 'kb-editor').getAttribute('aria-label');
    result = { regions, treeAttrs, announced, readOrder, editOrder, editorLabel };
    break;
  }
  case 'analysis': {
    let polls = 0;
    const running = { state: 'running', message: 'run', estimate: {} };
    routes = {
      ...baseRoutes(),
      'GET /projects/demo/onboarding/state': () => [200, polls++ < 3 ? (calls.some(c => c.method === 'POST' && c.path.endsWith('/onboarding/start')) ? running : { state: 'not-started', message: 'no', estimate: {} })
        : { state: 'completed', message: 'The analysis finished with 4 new knowledge base proposals to review.', estimate: {} }],
      'GET /projects/demo/onboarding/estimate': () => [200, { agentRuns: 1, maxSteps: 30, maxTokens: 200000 }],
      'POST /projects/demo/onboarding/start': () => [202, { state: 'running', message: 'run', estimate: {} }],
    };
    const dialogButtons = () => dialog.querySelectorAll('button');
    const starts = () => calls.filter(c => c.method === 'POST' && c.path.endsWith('/onboarding/start'));
    const view = await page();
    const btn = part(view, 'kb-analysis-btn');
    const beforeClick = { starts: starts().length, estimates: calls.filter(c => c.path.endsWith('/onboarding/estimate')).length };
    btn.click();
    await tick();
    const asked = { open: dialog.open === true, text: dialog.textContent, startsWhileAsking: starts().length };
    dialogButtons()[0].click(); // Cancel
    await tick();
    const afterCancel = { starts: starts().length, enabled: btn.disabled === false };
    btn.click();
    await tick();
    dialogButtons()[1].click(); // Confirm
    await tick();
    const startBody = starts().map(c => c.body);
    const status = part(view, 'kb-analysis-status').textContent;
    const link = part(view, 'kb-analysis-proposals');
    link?.click();
    await tick();
    result = { beforeClick, asked, afterCancel, startBody, status, linked: link !== null, proposalsShown: part(view, 'kb-proposals-view') !== null, address: addresses.at(-1) };
    break;
  }
  case 'system': {
    const generated = { path: 'system/pipeline', title: 'Pipeline', kind: 'system', tags: ['generated'], markdown: 'The pipeline in use.', generated: true, source: { label: 'Settings: pipeline', route: 'settings' }, linksTo: [], linkedFrom: [], roles: [], sources: [], version: null };
    routes = {
      ...baseRoutes(),
      'GET /projects/demo/kb/tree': () => [200, { ...sampleTree, system: [{ path: 'system/pipeline', title: 'Pipeline', kind: 'system', tags: ['generated'] }, { path: 'system/agent-roles', title: 'Agent roles', kind: 'system', tags: ['generated'] }] }],
      'GET /projects/demo/kb/entry': () => [200, generated],
    };
    const view = await page(['system/pipeline']);
    const tree = part(view, 'kb-tree');
    result = {
      rows: rowsOf(tree).map(r => (r.hasClass('tree-group') ? 'G:' : 'E:') + r.querySelector('.tree-title').textContent).slice(0, 4),
      count: part(view, 'kb-count').textContent,
      chip: part(view, 'kb-generated')?.textContent ?? null,
      source: part(view, 'kb-source')?.getAttribute('href') ?? null,
      sourceInBar: part(view, 'kb-source')?.parentNode?.parentNode === part(view, 'kb-generated-bar'),
      barText: part(view, 'kb-generated-bar')?.textContent ?? null,
      edit: part(view, 'kb-edit') !== null,
      remove: part(view, 'kb-delete') !== null,
      addSkill: part(view, 'kb-add-skill') !== null,
      starterPosts: calls.filter(c => c.method === 'POST' && c.path.endsWith('/kb/starters')).length,
    };
    break;
  }
  case 'folder': {
    // The Knowledge folder group (task 1197): a subfolder, a file with text, a 0-byte file and an empty subfolder; then a missing folder.
    const fe = (path, title, empty, size) => ({ name: path.split('/').pop(), path, type: 'entry', empty, size, kind: empty ? null : 'note', title: empty ? path.split('/').pop() : title, children: [] });
    const fd = (path, empty, children = []) => ({ name: path.split('/').pop(), path, type: 'folder', empty, kind: null, title: path.split('/').pop(), children });
    const group = {
      path: 'D:\\notes', exists: true, hash: '3f9a0c21d7e4', warning: null, count: 3,
      nodes: [fd('folder/area', false, [fe('folder/area/plan.md', 'The plan', false, 40)]), fd('folder/later', true), fe('folder/empty.md', null, true, 0), fe('folder/blank.md', null, true, 3)],
    };
    const emptyEntry = { path: 'folder/empty.md', title: 'empty.md', kind: 'note', tags: [], markdown: '', empty: true, size: 0, version: 'v', linksTo: [], linkedFrom: [], roles: [], sources: [], folder: { path: 'D:\\notes', file: 'D:\\notes\\empty.md', hash: '3f9a0c21d7e4' } };
    routes = { ...baseRoutes(), 'GET /projects/demo/kb/tree': () => [200, { ...sampleTree, folder: group }], 'GET /projects/demo/kb/entry': () => [200, emptyEntry] };
    const open = await page(['folder/empty.md']);
    const tree = part(open, 'kb-tree');
    const rows = rowsOf(tree);
    const info = part(open, 'kb-folder-info');
    const readerOf = v => ({
      badge: part(v, 'kb-empty-badge')?.textContent ?? null,
      bar: part(v, 'kb-empty-bar')?.textContent ?? null,
      pencil: { disabled: part(v, 'kb-edit')?.disabled ?? null, label: part(v, 'kb-edit')?.getAttribute('aria-label') ?? null },
      remove: part(v, 'kb-delete') !== null,
      path: v.querySelector('.kb-path')?.textContent ?? null,
    });
    const reader = readerOf(open);
    // The group is drawn after Workspace/System and before the kind groups; the bar's count does not include its files.
    const order = rows.filter(r => r.hasClass('tree-group')).map(r => r.querySelector('.tree-title').textContent);
    const folderRows = rows.filter(r => !r.hasClass('tree-group') && r.dataset.path?.startsWith('folder/'));
    const tags = r => r.querySelectorAll('.tree-tag').map(t => ({ text: t.textContent, title: t.getAttribute('title') }));
    // Missing folder: still drawn, with its warning, a count of 0 and no rows.
    routes = { ...baseRoutes(), 'GET /projects/demo/kb/tree': () => [200, { ...sampleTree, folder: { path: 'D:\\gone', exists: false, hash: null, warning: 'The knowledge folder D:\\gone was not found.', count: 0, nodes: [] } }] };
    const missing = await page();
    const mgroup = rowsOf(part(missing, 'kb-tree')).find(r => r.dataset.kind === 'folder');
    routes = baseRoutes();
    const none = await page();
    result = {
      order, count: part(open, 'kb-count').textContent,
      groupCount: rows.find(r => r.dataset.kind === 'folder').querySelector('.tree-count').textContent,
      info: { text: info.textContent, path: part(open, 'kb-folder-path').textContent, hash: part(open, 'kb-folder-hash').textContent, warning: part(open, 'kb-folder-warning') !== null },
      rows: folderRows.map(r => ({ path: r.dataset.path, title: r.querySelector('.tree-title').textContent, empty: r.hasClass('is-empty'), label: r.getAttribute('aria-label'), expanded: r.getAttribute('aria-expanded'), tags: tags(r) })),
      reader,
      missing: {
        drawn: mgroup !== undefined, count: mgroup?.querySelector('.tree-count').textContent ?? null,
        warning: part(missing, 'kb-folder-warning')?.textContent ?? null, role: part(missing, 'kb-folder-warning')?.getAttribute('role') ?? null,
        folderRows: rowsOf(part(missing, 'kb-tree')).filter(r => r.dataset.path?.startsWith('folder/')).length,
      },
      unsetDrawn: rowsOf(part(none, 'kb-tree')).some(r => r.dataset.kind === 'folder'),
    };
    break;
  }
  case 'group': {
    const entries = kbTree.flattenEntries(sampleTree.roots);
    const groups = kbTree.groupByKind([...entries, { path: 'x.md', title: 'X', kind: 'zeta', tags: [] }]);
    result = { kinds: groups.map(g => g.kind), labels: groups.map(g => g.label), firstRule: groups[0].entries.map(e => e.title) };
    break;
  }
  case 'staledays': {
    const ago = n => { const d = new Date(); d.setDate(d.getDate() - n); return kbTree.isoDay(d); };
    const today = new Date();
    const rule = e => kbTree.staleSince(e, today);
    result = {
      constant: kbTree.STALE_DAYS,
      reviewed90: rule({ reviewed: ago(90), updated: null }), reviewed10: rule({ reviewed: ago(10), updated: null }),
      reviewed60: rule({ reviewed: ago(60), updated: null }), reviewed61: rule({ reviewed: ago(61), updated: null }),
      updatedNewer: rule({ reviewed: ago(90), updated: ago(5) }), reviewedNewer: rule({ reviewed: ago(5), updated: ago(90) }),
      onlyUpdatedOld: rule({ updated: ago(70) }),
      neither: rule({ reviewed: null, updated: null }), missingFields: rule({}),
      bad: rule({ reviewed: 'last week', updated: null }), badWithGood: rule({ reviewed: 'x', updated: ago(70) }), impossible: rule({ reviewed: '2026-02-30' }),
      byText: kbTree.staleSince({ reviewed: '2026-10-06' }, '2026-12-06'), byTextEdge: kbTree.staleSince({ reviewed: '2026-10-07' }, '2026-12-06'),
      ago90: ago(90), ago61: ago(61),
    };
    break;
  }
  case 'notreviewed': {
    const ago = n => { const d = new Date(); d.setDate(d.getDate() - n); return kbTree.isoDay(d); };
    const today = kbTree.isoDay(new Date());
    const old = ago(90);
    const dated = (path, title, kind, updated, reviewed) => ({ ...entry(path, title, kind), updated, reviewed });
    let reviewedNow = false;
    const tree = () => ({ roots: [
      folder('docs/knowledge', [
        dated('docs/knowledge/coding-style.md', 'Coding style', 'rule', null, reviewedNow ? today : old),
        dated('docs/knowledge/glossary.md', 'Words we use', 'glossary', ago(5), ago(90)),
        dated('docs/knowledge/scratch.md', 'Scratch', 'note', null, null),
      ]),
      folder('docs/adr', [entry('docs/adr/0001-storage.md', 'Store tasks as files', 'adr')]),
    ], system: [{ path: 'system/pipeline', title: 'Pipeline', kind: 'system', tags: ['generated'] }] });
    const file = () => ({
      path: 'docs/knowledge/coding-style.md', title: 'Coding style', kind: 'rule', tags: ['code', 'style'], status: 'active', updated: '2026-08-01',
      reviewed: reviewedNow ? today : old, sources: ['12'], always: true, roles: ['implementer'], hasFrontMatter: true, version: reviewedNow ? 'v2' : 'v1',
      markdown: 'Keep it short.', linksTo: [], linkedFrom: [],
    });
    const other = p => ({ path: p, title: 'Other', kind: 'note', tags: [], sources: [], roles: [], hasFrontMatter: true, version: 'o', markdown: 'x', linksTo: [], linkedFrom: [],
      updated: p.endsWith('glossary.md') ? ago(5) : null, reviewed: null });
    let failPut = true; let release = null;
    routes = {
      ...baseRoutes(),
      'GET /projects/demo/kb/tree': () => [200, tree()],
      'GET /projects/demo/kb/entry': p => {
        const path = decodeURIComponent(p.split('path=')[1]);
        return [200, path === 'docs/knowledge/coding-style.md' ? file() : other(path)];
      },
      'PUT /projects/demo/kb/entry': (_p, b) => (failPut
        ? [409, { error: 'The entry changed since it was loaded.' }]
        : new Promise(r => { release = () => { reviewedNow = true; r([200, { ...b, version: 'v2', update: { mode: 'working-tree' } }]); }; })),
    };
    const shownToasts = [];
    const appendToast = toasts.append.bind(toasts);
    toasts.append = (...items) => { for (const t of items) shownToasts.push({ text: t.textContent, bad: t.hasClass?.('bad') === true }); appendToast(...items); };
    const view = await page(['docs/knowledge/coding-style.md']);
    const dots = () => Object.fromEntries(rowsOf(part(view, 'kb-tree')).filter(r => r.hasClass('tree-entry')).map(r => {
      const d = r.querySelector('[data-part="kb-stale-tag"]');
      return [r.dataset.path, d ? { title: d.getAttribute('title'), label: d.getAttribute('aria-label'), role: d.getAttribute('role'), cls: d.className, rowTitle: r.getAttribute('title') } : null];
    }));
    const bar = () => part(view, 'kb-stale-bar');
    const before = { dots: dots(), bar: bar()?.textContent ?? null, why: bar()?.querySelector('.kb-nb-why')?.textContent ?? null, state: bar()?.className ?? null,
      button: part(view, 'kb-mark-reviewed')?.className ?? null, buttonText: part(view, 'kb-mark-reviewed')?.textContent ?? null,
      facts: part(view, 'kb-facts').textContent };
    // a failed save keeps the bar and the dot, says so, and gives the button back
    part(view, 'kb-mark-reviewed').click();
    await tick();
    const failed = { bar: bar() !== null, button: part(view, 'kb-mark-reviewed') !== null, busyGone: bar()?.getAttribute('aria-busy') === null, dot: dots()['docs/knowledge/coding-style.md'] !== null,
      announce: part(view, 'kb-announce').textContent, toast: shownToasts.at(-1), focused: document.activeElement === part(view, 'kb-mark-reviewed') };
    // a good save: busy state while it runs, one PUT only
    failPut = false;
    part(view, 'kb-mark-reviewed').click();
    await tick();
    const busy = { aria: bar()?.getAttribute('aria-busy'), status: part(view, 'kb-stale-busy')?.textContent ?? null, role: part(view, 'kb-stale-busy')?.getAttribute('role'),
      buttonGone: part(view, 'kb-mark-reviewed') === null, puts: calls.filter(c => c.method === 'PUT').length };
    release();
    await tick();
    const put = calls.filter(c => c.method === 'PUT').at(-1);
    const after = { bar: bar() !== null, dots: dots(), facts: part(view, 'kb-facts').textContent, toast: shownToasts.at(-1), today, announce: part(view, 'kb-announce').textContent };
    // system pages and decision records never get a marker or a bar
    rowsOf(part(view, 'kb-tree')).find(r => r.dataset.path === 'docs/adr/0001-storage.md').click();
    await tick();
    const adr = { bar: bar() !== null, dot: dots()['docs/adr/0001-storage.md'] };
    // an entry with neither date says "Not reviewed yet"
    rowsOf(part(view, 'kb-tree')).find(r => r.dataset.path === 'docs/knowledge/scratch.md').click();
    await tick();
    const none = { bar: bar()?.textContent ?? null, why: bar()?.querySelector('.kb-nb-why')?.textContent ?? null };
    // a fresh entry has no bar
    rowsOf(part(view, 'kb-tree')).find(r => r.dataset.path === 'docs/knowledge/glossary.md').click();
    await tick();
    const fresh = { bar: bar() !== null };
    result = { before, failed, busy, put: put.body, after, adr, none, fresh };
    break;
  }
  case 'summary': {
    const withSummary = (path, title, kind, summary) => ({ ...entry(path, title, kind), summary });
    const tree = { roots: [folder('docs/knowledge', [
      withSummary('docs/knowledge/a.md', 'Flaky tests', 'rule', '  Tests fail only under load  '),
      withSummary('docs/knowledge/b.md', 'Blank', 'rule', '   '),
      withSummary('docs/knowledge/c.md', 'Markup', 'rule', '<b>bold</b> long text'),
      entry('docs/knowledge/d.md', 'Plain', 'rule'),
    ])], system: [{ path: 'system/pipeline', title: 'Pipeline', kind: 'system', tags: ['generated'], summary: 'must not show' }] };
    routes = { ...baseRoutes(), 'GET /projects/demo/kb/tree': () => [200, tree] };
    const flat = kbTree.flattenEntries(tree.roots).map(e => e.summary);
    const view = await page();
    const rows = rowsOf(part(view, 'kb-tree'));
    const row = p => rows.find(r => r.dataset.path === p);
    const a = row('docs/knowledge/a.md');
    const d = row('docs/knowledge/d.md');
    const describe = r => ({
      cls: r.className, title: r.getAttribute('title'),
      summary: r.querySelector('.kb-entry-summary')?.textContent ?? null,
      textWrapper: r.querySelector('.kb-entry-text') !== null,
      titleInWrapper: r.querySelector('.kb-entry-text')?.querySelector('.tree-title') != null,
      titleDirect: r.children.some(c => c.hasClass?.('tree-title')),
    });
    result = {
      flat, a: describe(a), blank: describe(row('docs/knowledge/b.md')), markup: describe(row('docs/knowledge/c.md')), plain: describe(d),
      groupSummaries: rows.filter(r => r.hasClass('tree-group')).map(r => r.querySelector('.kb-entry-summary')).filter(Boolean).length,
      systemSummaries: rows.filter(r => r.hasClass('tree-entry') && !r.dataset.path.startsWith('docs/')).filter(r => r.querySelector('.kb-entry-summary')).length,
      systemRows: rows.filter(r => !r.dataset.path?.startsWith('docs/') && r.hasClass('tree-entry')).length,
    };
    break;
  }
  case 'refresh': {
    const stale = { id: 4, kind: 'ChangeEntry', targetPath: 'docs/knowledge/coding-style.md', diff: '@@ -1,2 +1,2 @@\n-a\n+b\n c', reason: 'Task 9 changed the style.', cannotApply: 'The diff does not apply: hunk 1 does not match the file.', revision: 1, sourceTaskIds: ['9'], createdAt: '2026-12-01T00:00:00Z' };
    let items = [stale];
    let finish = null;
    let fail = false;
    routes = {
      ...baseRoutes(),
      'GET /projects/demo/kb/proposals': () => [200, items],
      'POST /projects/demo/kb/proposals/4/refresh': () => (fail ? [409, { error: 'No earlier version was found.' }]
        : new Promise(r => { finish = () => { items = [{ ...stale, diff: '@@ -1,2 +1,2 @@\n-a\n+b\n d', cannotApply: null, revision: 2, refreshedAt: new Date().toISOString() }]; r([200, { refresh: 'merged' }]); }; })),
      'POST /projects/demo/kb/proposals/4/accept': () => [200, { update: { mode: 'working-tree' } }],
    };
    const view = await page();
    const card = () => part(view, 'kb-proposals').querySelector('section');
    const names = () => card().querySelectorAll('button.bt').map(b => b.textContent);
    const before = { title: card().querySelector('.kb-prop-title').textContent, why: card().querySelector('.kb-nb-why').textContent, buttons: names(),
      refreshClass: part(view, 'kb-refresh').className, accept: part(view, 'kb-accept') !== null };
    fail = true;
    part(view, 'kb-refresh').click();
    await tick();
    const failed = { toast: toastLog.join('|'), buttons: names(), calls: calls.filter(c => c.path.endsWith('/refresh')).length };
    fail = false;
    part(view, 'kb-refresh').click();
    await tick();
    const refreshing = { status: part(view, 'kb-prop-busy')?.textContent ?? null, busy: card().getAttribute('aria-busy'), refreshGone: part(view, 'kb-refresh') === null };
    finish();
    await tick();
    const after = { title: card().querySelector('.kb-prop-title').textContent, why: card().querySelector('.kb-nb-why')?.textContent ?? null, buttons: names(),
      meta: card().querySelector('.kb-prop-meta').textContent, rev: card().querySelector('.kb-prop-rev') !== null,
      focusOnAccept: globalThis.document.activeElement === part(view, 'kb-accept'), toast: toastLog.join('|'), noAcceptCallYet: calls.filter(c => c.path.endsWith('/accept')).length };
    result = { before, failed, refreshing, after };
    break;
  }
  case 'conflict':
  case 'malformed': {
    const malformed = scenario === 'malformed';
    const item = { id: 5, kind: 'ChangeEntry', targetPath: 'docs/knowledge/coding-style.md', diff: '@@ -1,1 +1,1 @@\n-a\n+new line', reason: 'r', cannotApply: malformed ? 'The diff is malformed near \'x\'.' : 'The diff does not apply.',
      malformed, conflict: !malformed, addedLines: ['new line'], revision: 1, sourceTaskIds: ['9'], createdAt: '2026-12-01T00:00:00Z' };
    let items = [item];
    routes = {
      ...baseRoutes(),
      'GET /projects/demo/kb/proposals': () => [200, items],
      'GET /projects/demo/kb/proposals/5/edit': () => [200, { path: item.targetPath, text: 'current file\n', version: 'v1', diff: item.diff, addedLines: ['new line'], malformed }],
      'POST /projects/demo/kb/proposals/5/edit-accept': () => { items = []; return [200, { status: 'accepted', update: { mode: 'working-tree' } }]; },
    };
    const view = await page();
    const card = part(view, 'kb-proposals').querySelector('section');
    const buttons = card.querySelectorAll('button.bt').map(b => b.textContent);
    const bar = { title: card.querySelector('.kb-prop-title').textContent, why: card.querySelector('.kb-nb-why').textContent, buttons, refresh: part(view, 'kb-refresh') !== null, accept: part(view, 'kb-accept') !== null,
      editClass: part(view, 'kb-edit-accept').className };
    part(view, 'kb-edit-accept').click();
    await tick();
    const editor = part(view, 'kb-editor');
    const text = editor.querySelector('textarea');
    const side = part(view, 'kb-merge-proposed');
    const opened = { heading: editor.querySelector('h1').textContent, state: part(editor, 'kb-unsaved').textContent, label: text.getAttribute('aria-label'), value: text.value,
      side: side.textContent, sideTab: side.getAttribute('tabindex'), focus: globalThis.document.activeElement === text, queueHidden: part(view, 'kb-proposals-view').hidden };
    text.value = 'edited file\n';
    text.fire('input');
    const dirty = part(editor, 'kb-unsaved').textContent;
    editor.fire('submit');
    await tick();
    const body = calls.find(c => c.path.endsWith('/edit-accept'))?.body ?? null;
    result = { bar, opened, dirty, body, queueAfter: part(view, 'kb-proposals-view').hidden, editorGone: part(view, 'kb-editor') === null, toast: toastLog.join('|') };
    break;
  }
  case 'reject-all': {
    const base = { kind: 'ChangeEntry', targetPath: 'docs/knowledge/coding-style.md', diff: '@@ -1,1 +1,1 @@\n-a\n+b', reason: 'r', sourceTaskIds: ['9'], createdAt: '2026-12-01T00:00:00Z', revision: 1 };
    let items = [
      { ...base, id: 1, cannotApply: 'The diff does not apply.' },
      { ...base, id: 2, needsRewrite: true, rewriteReason: 'It names files the branch does not have.' },
      { ...base, id: 3, revision: 2, refreshedAt: '2026-12-02T00:00:00Z' },
      { ...base, id: 4, cannotApply: 'The diff does not apply.', conflict: true },
      { ...base, id: 5, cannotApply: 'The diff is malformed.', malformed: true },
      { id: 6, kind: 'NewEntry', targetPath: 'docs/knowledge/n.md', content: '# N', reason: 'r', cannotApply: 'exists already.', sourceTaskIds: ['9'], createdAt: '2026-12-01T00:00:00Z' },
    ];
    routes = { ...baseRoutes(), 'GET /projects/demo/kb/proposals': () => [200, items] };
    for (const p of items) routes[`POST /projects/demo/kb/proposals/${p.id}/reject`] = () => { items = items.filter(x => x.id !== p.id); return [200, { status: 'rejected' }]; };
    const view = await page();
    const cards = () => part(view, 'kb-proposals').querySelectorAll('section');
    const shown = cards().map(c => ({ id: c.dataset.id, buttons: c.querySelectorAll('button.bt').map(b => b.textContent) }));
    const rejected = [];
    for (let i = 0; i < 6; i++) {
      const c = cards()[0];
      rejected.push(c.dataset.id);
      c.querySelector('[data-part="kb-reject"]').click();
      await tick();
    }
    result = { shown, rejected, rejectCalls: calls.filter(c => c.path.endsWith('/reject')).map(c => c.path), left: cards().length };
    break;
  }
  case 'recent': {
    const restoreDate = fixToday();
    const dated = (path, title, kind, updated) => ({ ...entry(path, title, kind), updated });
    const treeOf = items => ({ roots: [folder('docs/knowledge', items)] });
    const rowsText = view => rowsOf(part(view, 'kb-tree')).map(r => (r.hasClass('tree-group') ? 'G:' : 'E:') + r.querySelector('.tree-title').textContent);
    routes = { ...baseRoutes(), 'GET /projects/demo/kb/tree': () => [200, treeOf([
      dated('docs/knowledge/a-old.md', 'Old', 'rule', '2026-11-06'),
      dated('docs/knowledge/b-today.md', 'Today one', 'rule', '2026-12-06'),
      dated('docs/knowledge/c-yday.md', 'Yesterday one', 'note', '2026-12-05'),
      dated('docs/knowledge/d-edge.md', 'Edge', 'note', '2026-11-30'),
      dated('docs/knowledge/e-seven.md', 'Seven days', 'note', '2026-11-29'),
      dated('docs/knowledge/f-future.md', 'Future', 'note', '2026-12-07'),
      dated('docs/knowledge/g-bad.md', 'Bad', 'note', 'soon'),
      entry('docs/knowledge/h-none.md', 'None', 'note'),
    ])] };
    const view = await page();
    const rows = rowsOf(part(view, 'kb-tree'));
    const recentRows = [];
    let inRecent = false;
    for (const r of rows) {
      if (r.hasClass('tree-group')) inRecent = r.dataset.kind === 'recent';
      else if (inRecent) recentRows.push(r);
    }
    const group = rows.find(r => r.dataset.kind === 'recent');
    const dates = recentRows.map(r => ({ text: part(r, 'kb-date')?.textContent, title: part(r, 'kb-date')?.getAttribute('title') }));
    const kindRows = rows.filter(r => r.hasClass('tree-entry') && r.dataset.path === 'docs/knowledge/b-today.md').length;
    const groupCountLabel = group.querySelector('.tree-count').getAttribute('aria-label');
    const count = part(view, 'kb-count').textContent;
    const rowsOpen = rowsText(view);
    // closing the group hides its rows and is remembered under 'recent'
    group.click();
    await tick();
    const closed = rowsText(view);
    const stored = store.get('autopilot.kb.closed.demo') ?? null;
    // a tree with nothing recent has no group
    routes = { ...baseRoutes(), 'GET /projects/demo/kb/tree': () => [200, treeOf([dated('docs/knowledge/a-old.md', 'Old', 'rule', '2026-11-06'), entry('docs/knowledge/h-none.md', 'None', 'note')])] };
    const none = await page();
    const noneRows = rowsText(none);
    const noneDates = rowsOf(part(none, 'kb-tree')).filter(r => part(r, 'kb-date')).length;
    result = {
      first: rowsOpen[0], recentTitles: recentRows.map(r => r.querySelector('.tree-title').textContent), dates,
      groupLevel: group.getAttribute('aria-level'), expanded: group.getAttribute('aria-expanded'), groupCount: group.querySelector('.tree-count').textContent, groupCountLabel,
      recentEnd: recentRows.map(r => r.hasClass('kb-recent-end')), todayRowsTotal: kindRows, count, closed, stored, noneRows, noneDates,
      kindGroupCounts: rows.filter(r => r.hasClass('tree-group') && r.dataset.kind !== 'recent').map(r => r.querySelector('.tree-count').textContent),
      weekHelper: kbTree.changedThisWeek([{ path: 'a', title: 'A', updated: '2026-12-06' }, { path: 'b', title: 'B', updated: '2026-11-30' }, { path: 'c', title: 'C', updated: '2026-11-29' }], new Date()).map(e => e.path),
      flat: kbTree.flattenEntries(treeOf([dated('docs/knowledge/x.md', 'X', 'note', '2026-12-01'), entry('docs/knowledge/y.md', 'Y', 'note')]).roots).map(e => e.updated),
    };
    restoreDate();
    break;
  }
  case 'ask-row':
  case 'ask-answer':
  case 'ask-states':
  case 'ask-phone': {
    // The Ask pane (task 728). Each scenario below draws the real knowledge.js and knowledge-ask.js.
    const answerBody = { state: 'answered', answer: 'The gate builds in a clean copy [1]. The record explains why [2]. Not a cite [9]. Code `a[1]` stays. <b>x</b>', seconds: 18,
      sources: [{ path: 'docs/knowledge/area/build.md', title: 'Build steps', kind: 'rule' }, { path: 'docs/adr/0001-storage.md', title: 'Store tasks as files', kind: 'adr' },
        { path: 'folder/plans/later.md', title: 'Later plan', kind: 'note' }] };
    const entryRoute = p => [200, { path: decodeURIComponent(p.split('path=')[1]), title: 'Opened entry', kind: 'rule', tags: [], sources: [], roles: [], markdown: 'x', linksTo: [], linkedFrom: [], version: 'v' }];
    const askRoutes = (reply) => ({ ...baseRoutes(), 'GET /projects/demo/kb/entry': entryRoute, 'POST /projects/demo/kb/ask': reply });
    const askCalls = () => calls.filter(c => c.method === 'POST' && c.path === '/projects/demo/kb/ask');
    const typeInto = (view, text) => { const el = part(view, 'kb-ask-input'); el.value = text; el.fire('input'); return el; };
    const tools = view => ({
      pane: () => part(view, 'kb-ask'), input: () => part(view, 'kb-ask-input'), submit: () => part(view, 'kb-ask-submit'),
      busy: () => part(view, 'kb-ask-busy'), error: () => part(view, 'kb-ask-error'), none: () => part(view, 'kb-ask-none'), answer: () => part(view, 'kb-ask-answer'),
    });
    if (scenario === 'ask-row') {
      routes = askRoutes(() => [200, answerBody]);
      const view = await page();
      const left = part(view, 'kb-left').querySelector('.kb-tree-card');
      const kids = left.children.map(c => c.getAttribute?.('data-part') ?? null);
      const row = part(view, 'kb-ask-btn');
      const before = { pressed: row.getAttribute('aria-pressed'), label: row.textContent, cls: row.className, pane: part(view, 'kb-ask') !== null, icon: row.querySelector('svg') !== null,
        iconShape: (() => { const s = row.querySelector('svg'); const c = s.querySelector('circle'); const d = s.querySelector('path'); return [s.getAttribute('width'), s.getAttribute('height'), c.getAttribute('fill'), c.getAttribute('stroke'), d.getAttribute('fill'), d.getAttribute('stroke')]; })() };
      const proposalsView = part(view, 'kb-proposals-view') !== null;
      row.click();
      await tick();
      const t = tools(view);
      const label = t.pane().querySelector('label');
      const primary = t.pane().querySelectorAll('button').filter(b => b.hasClass('p'));
      result = {
        order: [kids.indexOf('kb-proposals-btn'), kids.indexOf('kb-ask-btn'), kids.indexOf('kb-tree')], before, proposalsView,
        after: { pressed: row.getAttribute('aria-pressed'), proposalsPressed: part(view, 'kb-proposals-btn').getAttribute('aria-pressed'), proposalsGone: part(view, 'kb-proposals') === null },
        pane: { role: t.pane().getAttribute('role'), labelled: t.pane().getAttribute('aria-labelledby'), heading: t.pane().querySelector('h2').textContent, headingId: t.pane().querySelector('h2').getAttribute('id'),
          sub: t.pane().querySelector('.kb-pane-sub').textContent, label: label.textContent, labelFor: label.getAttribute('for'), inputId: t.input().getAttribute('id'), maxlength: t.input().getAttribute('maxlength'),
          placeholder: t.input().getAttribute('placeholder'), count: part(view, 'kb-ask-count').textContent, hint: t.pane().querySelector('.kb-ask-hint').textContent,
          primary: primary.length, primaryLabel: primary[0].textContent, submitDisabled: t.submit().disabled, focus: document.activeElement === t.input() },
        address: addresses.at(-1),
      };
      // The row hides with the proposals row while the search box has text.
      routes['GET /projects/demo/kb/search'] = () => [200, { query: 'build', results: [] }];
      const box = part(view, 'kb-search');
      box.value = 'build'; box.fire('input'); await tick();
      const hiddenInSearch = { ask: row.hidden, proposals: part(view, 'kb-proposals-btn').hidden };
      box.value = ''; box.fire('input'); await tick();
      const routed = await page(['ask']);
      result.hiddenInSearch = hiddenInSearch;
      result.shownAgain = row.hidden;
      result.routed = { pane: part(routed, 'kb-ask') !== null, pressed: part(routed, 'kb-ask-btn').getAttribute('aria-pressed'), proposals: part(routed, 'kb-proposals') !== null, screen: routed.querySelector('[data-page="knowledge"]').getAttribute('data-screen') };
      result.fromRest = [kb.pathFromRest(['ask']), kb.pathFromRest(['proposals']), kb.pathFromRest([]), kb.pathFromRest(['docs/knowledge/a.md'])];
    } else if (scenario === 'ask-answer') {
      let release = null;
      routes = askRoutes(() => new Promise(r => { release = () => r([200, answerBody]); }));
      const view = await page();
      const t = tools(view);
      part(view, 'kb-ask-btn').click();
      await tick();
      const input = typeInto(view, '  Why does the gate build on a clean checkout?  ');
      const typed = { count: part(view, 'kb-ask-count').textContent, disabled: t.submit().disabled };
      // plain Enter adds a new line and asks nothing; Ctrl+Enter asks
      input.fire('keydown', { key: 'Enter' });
      const afterEnter = askCalls().length;
      input.fire('keydown', { key: 'Enter', ctrlKey: true });
      await tick();
      const running = {
        calls: askCalls().length, body: askCalls()[0]?.body, readonly: input.hasAttribute('readonly'), submitDisabled: t.submit().disabled,
        status: t.busy()?.getAttribute('role'), live: t.busy()?.getAttribute('aria-live'), text: t.busy()?.textContent ?? null, spinner: t.busy()?.querySelector('.spinner') !== null,
        cancel: t.busy()?.querySelector('[data-part="kb-ask-cancel"]')?.className ?? null, busyAttr: t.pane().getAttribute('aria-busy'),
        treeUsable: part(view, 'kb-search').disabled !== true && rowsOf(part(view, 'kb-tree')).length > 0,
      };
      // a second Ctrl+Enter while running does not start another run
      input.fire('keydown', { key: 'Enter', ctrlKey: true });
      const stillOne = askCalls().length;
      release();
      await tick();
      const sources = t.answer().querySelectorAll('.kb-ask-src');
      const links = sources.map(s => s.querySelector('a'));
      result = {
        typed, afterEnter, running, stillOne, busyGone: t.busy() === null, readonlyAfter: input.hasAttribute('readonly'), valueKept: input.value,
        answer: { live: t.answer().getAttribute('aria-live'), question: t.answer().querySelector('.kb-ask-q').textContent, html: part(view, 'kb-ask-body').innerHTML,
          heading: part(view, 'kb-ask-sources').querySelector('h3').textContent, foot: t.answer().querySelector('.kb-ask-foot').textContent,
          kinds: sources.map(s => s.querySelector('.kb-kind').textContent), titles: links.map(a => a.textContent), hrefs: links.map(a => a.getAttribute('href')),
          paths: sources.map(s => s.querySelector('.kb-path').textContent), focusKept: document.activeElement === input },
      };
      // open the second source (a decision record): the reader shows it; Ask a question shows the answer again
      links[1].click();
      await tick();
      const opened = { reader: part(view, 'kb-reader')?.getAttribute('data-path') ?? (part(view, 'dec-reader') ? 'docs/adr/' + part(view, 'dec-reader').dataset.file : null), askGone: part(view, 'kb-ask') === null, address: addresses.at(-1), pressed: part(view, 'kb-ask-btn').getAttribute('aria-pressed') };
      part(view, 'kb-ask-btn').click();
      await tick();
      const back = { value: part(view, 'kb-ask-input').value, question: part(view, 'kb-ask-answer')?.querySelector('.kb-ask-q').textContent ?? null, sources: part(view, 'kb-ask').querySelectorAll('.kb-ask-src').length, calls: askCalls().length };
      // a source of the knowledge folder opens that entry in the reader
      part(view, 'kb-ask').querySelectorAll('.kb-ask-src')[2].querySelector('a').click();
      await tick();
      result.folderOpened = { reader: part(view, 'kb-reader')?.getAttribute('data-path') ?? null, address: addresses.at(-1) };
      // a reload (a new page) starts empty and nothing went to localStorage
      const fresh = await page(['ask']);
      result.opened = opened;
      result.back = back;
      result.fresh = { value: part(fresh, 'kb-ask-input').value, answer: part(fresh, 'kb-ask-answer') !== null };
      result.stored = store.size;
    } else if (scenario === 'ask-states') {
      let release = null;
      let mode = 'pending';
      routes = askRoutes(() => {
        if (mode === 'none') return [200, { state: 'no-answer', answer: '', sources: [], seconds: 4 }];
        if (mode === 'error') return [502, { error: 'Claude Code is not signed in on this computer.' }];
        if (mode === 'ok') return [200, answerBody];
        return new Promise(r => { release = () => r([200, answerBody]); });
      });
      const view = await page();
      const t = tools(view);
      part(view, 'kb-ask-btn').click();
      await tick();
      const input = typeInto(view, 'How are release notes written?');
      // Cancel: back to the question with its text kept, no answer, no error
      t.submit().click();
      await tick();
      const cancelButton = t.busy().querySelector('[data-part="kb-ask-cancel"]');
      cancelButton.click();
      await tick();
      const cancelled = { busy: t.busy() !== null, value: input.value, readonly: input.hasAttribute('readonly'), disabled: t.submit().disabled, answer: t.answer() !== null, error: t.error() !== null, focus: document.activeElement === input };
      // a late answer of the cancelled run is dropped
      release?.();
      await tick();
      const lateAnswer = t.answer() !== null;
      // Esc cancels too
      t.submit().click();
      await tick();
      t.pane().fire('keydown', { key: 'Escape' });
      await tick();
      const escaped = { busy: t.busy() !== null, value: input.value };
      // no answer: the amber bar and the New entry action
      mode = 'none';
      t.submit().click();
      await tick();
      const none = { bar: t.none()?.className ?? null, text: t.none()?.textContent ?? null, action: t.none()?.querySelector('[data-part="kb-ask-new"]')?.className ?? null, answer: t.answer() !== null, sources: view.querySelectorAll('.kb-ask-src').length };
      // an error: the banner, the question stays, Ask again retries
      mode = 'error';
      t.submit().click();
      await tick();
      const error = { class: t.error()?.className ?? null, role: t.error()?.getAttribute('role') ?? null, text: t.error()?.textContent ?? null, value: input.value, enabled: !t.submit().disabled, answer: t.answer() !== null, none: t.none() !== null };
      mode = 'ok';
      t.submit().click();
      await tick();
      const retried = { error: t.error() !== null, answer: t.answer() !== null, calls: askCalls().length };
      // a question that is too long is not sent
      typeInto(view, 'x'.repeat(501));
      const before = askCalls().length;
      t.submit().click();
      const tooLong = askCalls().length === before;
      // the New entry action of the no-answer bar opens the editor
      mode = 'none';
      typeInto(view, 'another question');
      t.submit().click();
      await tick();
      t.none().querySelector('[data-part="kb-ask-new"]').click();
      await tick();
      result = { cancelled, lateAnswer, escaped, none, error, retried, tooLong, newEntry: { askGone: part(view, 'kb-ask') === null, editor: part(view, 'kb-editor') !== null || part(view, 'kb-save') !== null } };
    } else {
      // phone: 375px wide
      globalThis.matchMedia = q => ({ matches: /max-width: (640|900)px/.test(q) });
      routes = askRoutes(() => [200, answerBody]);
      const view = await page();
      const layout = view.querySelector('[data-page="knowledge"]');
      const first = layout.getAttribute('data-screen');
      const inList = part(view, 'kb-ask-btn').parentNode === part(view, 'kb-proposals-btn').parentNode;
      part(view, 'kb-ask-btn').click();
      await tick();
      const opened = { screen: layout.getAttribute('data-screen'), backFocus: document.activeElement === part(view, 'kb-back') };
      typeInto(view, 'Why?');
      part(view, 'kb-ask-submit').click();
      await tick();
      const answered = part(view, 'kb-ask-answer') !== null;
      part(view, 'kb-back').click();
      await tick();
      const afterBack = { screen: layout.getAttribute('data-screen'), askKept: part(view, 'kb-ask') !== null };
      result = { first, inList, opened, answered, afterBack };
    }
    break;
  }
  case 'one-request': {
    // The tree answer is held back, so the page can be read before it is drawn.
    let release = null;
    const waiting = { ...sampleTree, proposals: 3, viewAt: '2026-12-08T10:15:00Z' };
    routes = { ...baseRoutes(), 'GET /projects/demo/kb/tree': () => new Promise(r => { release = () => r([200, waiting]); }) };
    const proposalCalls = () => calls.filter(c => c.path.startsWith('/projects/demo/kb/proposals')).length;
    const view = new FakeElement('main');
    const rendered = kb.render({ view, key: 'demo', rest: [], project: { key: 'demo' } });
    await tick();
    const loading = { text: part(view, 'kb-count').textContent, cls: part(view, 'kb-count').className, busy: part(view, 'kb-tree').getAttribute('aria-busy'),
      skeletons: part(view, 'kb-tree').querySelectorAll('.skeleton').length, proposalCalls: proposalCalls(), barHidden: part(view, 'kb-waiting').hidden,
      countHidden: part(view, 'kb-proposals-count').hidden };
    release();
    await rendered;
    await tick();
    // The knowledge base reads only: the analysis button also reads its own state.
    const reads = () => calls.filter(c => c.method === 'GET' && c.path.startsWith('/projects/demo/kb/')).map(c => c.path);
    const order = reads();
    const drawn = { text: part(view, 'kb-count').textContent, busy: part(view, 'kb-tree').getAttribute('aria-busy') };
    // With an entry open the list of proposals is never asked for: the count comes with the tree.
    calls.length = 0;
    routes = {
      ...baseRoutes(),
      'GET /projects/demo/kb/tree': () => [200, waiting],
      'GET /projects/demo/kb/entry': () => [200, { path: 'docs/knowledge/coding-style.md', title: 'Coding style', kind: 'rule', tags: [], sources: [], roles: [], markdown: 'x', linksTo: [], linkedFrom: [], version: 'v' }],
    };
    const open = await page(['docs/knowledge/coding-style.md']);
    const withEntry = { requests: reads(), count: part(open, 'kb-proposals-count').textContent, bar: part(open, 'kb-waiting').textContent };
    // A failed tree read leaves the count hidden.
    routes = { ...baseRoutes(), 'GET /projects/demo/kb/tree': () => [500, { error: 'No tree.' }] };
    const broken = await page(['docs/knowledge/coding-style.md']);
    result = { loading, order, drawn, withEntry, failed: { barHidden: part(broken, 'kb-waiting').hidden, countHidden: part(broken, 'kb-proposals-count').hidden, text: part(broken, 'kb-count').textContent } };
    break;
  }
  case 'pending-check': {
    const pending = { number: 175, url: 'https://example.com/pr/175', branch: 'kb/updates', files: [{ state: 'modified', path: 'docs/knowledge/coding-style.md' }] };
    const at = new Date(2026, 11, 8, 9, 5).toISOString();
    let answer = null;
    routes = {
      ...baseRoutes(),
      'GET /projects/demo/kb/tree': p => (p.includes('refresh=true') ? new Promise(r => { answer = r; }) : [200, { ...sampleTree, pending, proposals: 0, viewAt: at }]),
    };
    const shownToasts = [];
    const appendToast = toasts.append.bind(toasts);
    toasts.append = (...items) => { for (const t of items) shownToasts.push(t.textContent); appendToast(...items); };
    const view = await page();
    part(view, 'kb-pending-btn').click();
    const check = part(view, 'kb-pending-refresh');
    const line = () => part(view, 'kb-pending-checked').textContent;
    const refreshes = () => calls.filter(c => c.path === '/projects/demo/kb/tree?refresh=true').length;
    const dots = () => view.querySelectorAll('[data-part="kb-pending-tag"]').length;
    const before = { tag: check.tagName, type: check.getAttribute('type'), cls: check.className, label: check.textContent, line: line(), dots: dots() };
    check.focus();
    check.click();
    check.click();
    await tick();
    const busy = { label: check.textContent, disabled: check.getAttribute('aria-disabled'), busy: check.getAttribute('aria-busy'), spinner: check.querySelector('.spinner') !== null,
      focus: document.activeElement === check, calls: refreshes(), others: part(view, 'kb-new').disabled };
    answer([200, { ...sampleTree, pending, proposals: 0, viewAt: at }]);
    await tick();
    const open = { line: line(), label: check.textContent, disabled: check.getAttribute('aria-disabled'), focus: document.activeElement === check, shown: !part(view, 'kb-pending-box').hidden };
    check.click();
    await tick();
    answer([409, { error: 'git could not be read.' }]);
    await tick();
    const failed = { toast: shownToasts.at(-1), shown: !part(view, 'kb-pending-box').hidden, button: part(view, 'kb-pending-btn').hidden, label: check.textContent };
    check.click();
    await tick();
    answer([200, { ...sampleTree, pending: null, proposals: 0, viewAt: at }]);
    await tick();
    const merged = { button: part(view, 'kb-pending-btn').hidden, list: part(view, 'kb-pending-box').hidden, dots: dots(), announce: part(view, 'kb-announce').textContent,
      focus: document.activeElement === part(view, 'kb-proposals-btn') };
    // On a phone the button fills the list and the line is the short one.
    globalThis.matchMedia = q => ({ matches: /max-width: (640|900)px/.test(q) });
    const small = await page();
    const phone = { line: part(small, 'kb-pending-checked').textContent, button: part(small, 'kb-pending-refresh').style.cssText, toggle: part(small, 'kb-pending-btn').style.cssText };
    result = { before, busy, open, failed, merged, phone };
    break;
  }
  default:
    throw new Error('unknown scenario ' + scenario);
}
console.log(JSON.stringify(result));
