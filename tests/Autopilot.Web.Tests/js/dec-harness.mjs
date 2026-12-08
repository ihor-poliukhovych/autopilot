// Runs the real Knowledge page with its Decisions group (wwwroot/js/knowledge*.js, decisions-panel.js) against a small fake DOM and a fake fetch.
// Usage: node dec-harness.mjs <scenario> <js folder>. Prints one JSON object; DecisionsPageTests asserts on it.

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
const { parseRoute } = await import(url('routes.js'));

const items = [
  { file: '0001-storage.md', number: '0001', title: 'Store tasks as files', status: 'superseded by 0003', statusKind: 'superseded', supersededBy: '0003', date: '2026-11-01' },
  { file: '0002-secrets.md', number: '0002', title: 'Secrets stay out of the repo', status: 'accepted', statusKind: 'accepted', supersededBy: null, date: '2026-11-02' },
  { file: '0003-database.md', number: '0003', title: 'Tasks live in a database', status: 'proposed', statusKind: 'proposed', supersededBy: null, date: '2026-11-05' },
];
const record = (file, extra = {}) => {
  const it = items.find(i => i.file === file);
  return { ...it, markdown: `# ${it.number}. ${it.title}\n\n## Status\n\n${it.status}\n\nSee [the database](0003-database.md) and [the web](https://example.com).\n`, version: 'v-' + it.number,
    missingHeadings: ['Date', 'Context', 'Decision', 'Consequences'], linkedFrom: [], linksTo: [], ...extra };
};
const adrEntry = it => ({ name: it.file, path: `docs/adr/${it.file}`, type: 'entry', kind: 'adr', title: `${it.number}. ${it.title}`, tags: [], children: [] });
const treeOf = (list, pending = null) => ({
  roots: [
    { name: 'knowledge', path: 'docs/knowledge', type: 'folder', kind: null, title: null, tags: [], children: [{ name: 'style.md', path: 'docs/knowledge/style.md', type: 'entry', kind: 'rule', title: 'Coding style', tags: [], children: [] }] },
    { name: 'adr', path: 'docs/adr', type: 'folder', kind: null, title: null, tags: [], children: list.map(adrEntry) },
  ],
  pending,
});
const baseRoutes = (over = {}) => ({
  'GET /projects/demo/kb/tree': () => [200, treeOf(items)],
  'GET /projects/demo/kb/proposals': () => [200, []],
  'POST /projects/demo/kb/starters': () => [200, { created: [] }],
  'GET /projects/demo/decisions': () => [200, { path: 'docs/adr', exists: true, hasTemplate: true, items, changed: [] }],
  'GET /projects/demo/decisions/record': path => [200, record(new URLSearchParams(path.split('?')[1]).get('file'))],
  ...over,
});
const part = (el, name) => el.querySelector(`[data-part="${name}"]`);
const adrRows = view => part(view, 'kb-tree').querySelectorAll('.tree-entry').filter(r => (r.dataset.path || '').startsWith('docs/adr/'));
const groupRow = view => part(view, 'kb-tree').querySelectorAll('.tree-group').find(r => r.dataset.kind === 'adr');
async function page(rest = []) {
  const view = new FakeElement('main');
  await kb.render({ view, key: 'demo', rest, project: { key: 'demo' } });
  await tick();
  return view;
}
const dialogButtons = () => dialog.querySelectorAll('button');
const open = ['docs/adr/0002-secrets.md'];

let result;
switch (scenario) {
  case 'list': {
    routes = baseRoutes();
    const view = await page();
    const chipsRow = () => part(view, 'dec-status');
    const group = groupRow(view);
    const chips = adrRows(view).map(r => r.querySelector('.badge').textContent + '|' + r.querySelector('.badge').className);
    const all = adrRows(view).map(r => r.querySelector('.tree-title').textContent);
    const chipLabels = chipsRow().querySelectorAll('button').map(b => b.textContent);
    const byStatus = status => { part(view, 'dec-chip') && chipsRow().querySelectorAll('button').find(b => b.dataset.status === status).click(); return adrRows(view).map(r => r.dataset.path); };
    const proposed = byStatus('proposed');
    const cleared = byStatus('');
    group.click(); // fold the group: the chip row goes with it
    result = {
      label: group.querySelector('.tree-title').textContent, groupCount: group.querySelector('.tree-count').textContent,
      all, chips, chipLabels, proposed, cleared, chipsAfterFold: part(view, 'dec-status') !== null,
      newButton: part(view, 'dec-new').className + '|' + part(view, 'dec-new').textContent,
      newInGroupRow: part(view, 'dec-new').closest('.tree-group') !== null,
      pane: part(view, 'kb-pane').textContent,
    };
    break;
  }
  case 'empty-group': {
    routes = baseRoutes({
      'GET /projects/demo/kb/tree': () => [200, treeOf([])],
      'GET /projects/demo/decisions': () => [200, { path: 'docs/adr', exists: false, hasTemplate: false, items: [], changed: [] }],
    });
    const view = await page();
    result = { group: groupRow(view)?.querySelector('.tree-title').textContent ?? null, count: groupRow(view)?.querySelector('.tree-count').textContent ?? null, newButton: part(view, 'dec-new')?.textContent ?? null };
    break;
  }
  case 'pull-request': {
    // A project with a remote: the files that wait carry the pull request on their row and in the reader.
    const pending = { branch: 'autopilot/kb/updates', number: 42, url: 'https://example.test/pr/42', files: [{ path: 'docs/adr/0002-secrets.md', state: 'modified' }] };
    routes = baseRoutes({
      'GET /projects/demo/kb/tree': () => [200, treeOf(items, pending)],
      'GET /projects/demo/decisions': () => [200, { path: 'docs/adr', exists: true, items, changed: null, pullRequest: true, pending }],
    });
    const view = await page(open);
    result = {
      dots: adrRows(view).map(r => r.querySelector('.kb-pdot')?.getAttribute('title') ?? null),
      meta: part(view, 'dec-reader').querySelector('.kb-entry-meta').textContent,
      bar: part(view, 'kb-pending-btn').textContent,
    };
    break;
  }
  case 'read': {
    routes = baseRoutes();
    const view = await page(open);
    const reader = part(view, 'dec-reader');
    const body = part(view, 'dec-body');
    result = {
      heading: reader.querySelector('h1').textContent, file: reader.dataset.file,
      buttons: ['dec-edit', 'dec-supersede', 'dec-delete'].map(p => part(view, p)?.textContent),
      supersedeDisabled: part(view, 'dec-supersede').disabled,
      html: body.innerHTML, missing: part(view, 'dec-missing')?.textContent ?? null,
      screen: view.querySelector('[data-page="knowledge"]').getAttribute('data-screen'),
      selectedRows: adrRows(view).filter(r => r.hasClass('selected')).map(r => r.dataset.path),
      path: reader.querySelector('.kb-path').textContent,
    };
    break;
  }
  case 'read-click': {
    routes = baseRoutes();
    const view = await page();
    adrRows(view)[1].click();
    await tick();
    result = { address: addresses.at(-1), heading: part(view, 'dec-reader').querySelector('h1').textContent, announced: part(view, 'kb-announce').textContent };
    break;
  }
  case 'edit': {
    const puts = [];
    routes = baseRoutes({ 'PUT /projects/demo/decisions/record': (_p, body) => { puts.push(body); return [200, record('0002-secrets.md', { version: 'v-new', missingHeadings: [] })]; } });
    const view = await page(open);
    part(view, 'dec-edit').click();
    await tick();
    const area = part(view, 'dec-markdown');
    const first = { headings: part(view, 'dec-headings').textContent, unsaved: part(view, 'dec-unsaved').textContent };
    area.value = '# 0002. T\n\n## Status\n\naccepted\n\n## Date\n\nx\n\n## Context\n\nx\n\n## Decision\n\nx\n\n## Consequences\n\nx\n';
    area.fire('input');
    const second = { headings: part(view, 'dec-headings').textContent, unsaved: part(view, 'dec-unsaved').textContent };
    part(view, 'dec-editor').fire('submit');
    await tick();
    result = { first, second, puts, reader: part(view, 'dec-reader') !== null, toast: toastLog.join(' | ') };
    break;
  }
  case 'edit-conflict': {
    routes = baseRoutes({ 'PUT /projects/demo/decisions/record': () => [409, { error: 'The record changed since it was loaded.' }] });
    const view = await page(open);
    part(view, 'dec-edit').click();
    await tick();
    const area = part(view, 'dec-markdown');
    area.value = '# 0002. Mine\n'; area.fire('input');
    part(view, 'dec-editor').fire('submit');
    await tick();
    const error = part(view, 'dec-edit-error');
    result = { shown: error.hidden === false, text: error.textContent, stillEditing: part(view, 'dec-editor') !== null, kept: part(view, 'dec-markdown').value };
    break;
  }
  case 'new': {
    const posts = [];
    const created = { ...items[2], file: '0004-queue.md', number: '0004', title: 'Use a queue', status: 'proposed', statusKind: 'proposed' };
    let listed = items;
    const full = { ...created, markdown: '# 0004. Use a queue\n', version: 'v-4', missingHeadings: ['Date'], linkedFrom: [], linksTo: [] };
    routes = baseRoutes({
      'GET /projects/demo/kb/tree': () => [200, treeOf(listed)],
      'GET /projects/demo/decisions': () => [200, { path: 'docs/adr', exists: true, items: listed, changed: [] }],
      'POST /projects/demo/decisions/record': (_p, body) => { posts.push(body); listed = [...items, created]; return [201, { ...full, update: { mode: 'pull-request', number: 7, branch: 'autopilot/kb/updates' } }]; },
      'GET /projects/demo/decisions/record': () => [200, full],
    });
    const view = await page();
    part(view, 'dec-new').click();
    await tick();
    const form = part(view, 'dec-new-form') !== null;
    part(view, 'dec-new-form').fire('submit'); // empty title
    await tick();
    const emptyError = part(view, 'dec-new-error').textContent;
    const postsBefore = posts.length;
    part(view, 'dec-title').value = 'Use a queue';
    part(view, 'dec-new-form').fire('submit');
    await tick();
    result = { form, emptyError, postsBefore, posts, editor: part(view, 'dec-editor') !== null, address: addresses.at(-1), rows: adrRows(view).length, toast: toastLog.join(' | ') };
    break;
  }
  case 'delete': {
    const dels = [];
    routes = baseRoutes({
      'GET /projects/demo/decisions/record': path => [200, record(new URLSearchParams(path.split('?')[1]).get('file'), { linkedFrom: [{ file: '0003-database.md', number: '0003', title: 'Tasks live in a database' }] })],
      'DELETE /projects/demo/decisions/record': path => { dels.push(path); return [200, { deleted: true, update: { mode: 'pull-request', number: 7, branch: 'autopilot/kb/updates' } }]; },
    });
    const view = await page(open);
    part(view, 'dec-delete').click();
    await tick();
    const asked = { open: dialog.open === true, text: dialog.textContent, links: part(dialog, 'dec-delete-links')?.textContent ?? null, delsWhileAsking: dels.length };
    dialogButtons()[0].click(); // Cancel
    await tick();
    const afterCancel = dels.length;
    part(view, 'dec-delete').click();
    await tick();
    dialogButtons()[1].click(); // Delete
    await tick();
    result = { asked, afterCancel, dels, toast: toastLog.join(' | ') };
    break;
  }
  case 'supersede': {
    const posts = [];
    routes = baseRoutes({ 'POST /projects/demo/decisions/supersede': (_p, body) => { posts.push(body); return [200, { update: { mode: 'pull-request', number: 7, branch: 'autopilot/kb/updates' } }]; } });
    const view = await page(open);
    part(view, 'dec-supersede').click();
    await tick();
    const pick = part(dialog, 'dec-supersede-pick');
    const options = pick.querySelectorAll('option').map(o => o.textContent);
    const preselected = pick.value;
    dialogButtons()[1].click();
    await tick();
    result = { options, preselected, posts, toast: toastLog.join(' | ') };
    break;
  }
  case 'old-routes': {
    const hrefs = ['#/p/x/decisions/0007-model-per-role.md', '#/p/x/decisions', '#/p/x/knowledge', '#/p/x/tasks/3'];
    result = { routes: hrefs.map(h => parseRoute(h)) };
    break;
  }
  case 'group-route': {
    // The old Decisions address redirects to knowledge/decisions: the group is open (even if it was folded) and nothing is selected.
    store.set('autopilot.kb.closed.demo', JSON.stringify(['adr']));
    routes = baseRoutes();
    const view = await page(['decisions']);
    result = { rows: adrRows(view).length, chips: part(view, 'dec-status') !== null };
    break;
  }
  default:
    throw new Error('unknown scenario ' + scenario);
}
console.log(JSON.stringify(result));
