// Runs the real header switcher (wwwroot/js/projectswitch.js) against a small fake DOM with focus and bubbling keys.
// Usage: node projectswitch-dom-harness.mjs <scenario> <js folder>. Prints one JSON object.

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
    this.tagName = String(tag).toUpperCase(); this.children = []; this.attrs = {}; this.listeners = {}; this.style = { cssText: '', setProperty() {} };
    this.className = ''; this.value = ''; this.dataset = {};
    this.classList = { contains: c => this.className.split(/\s+/).includes(c) };
  }
  get hidden() { return 'hidden' in this.attrs; }
  set hidden(v) { if (v) this.attrs.hidden = ''; else delete this.attrs.hidden; }
  get textContent() { return this.children.map(c => c.textContent).join(''); }
  set textContent(v) { this.replaceChildren(String(v)); }
  setAttribute(k, v) { this.attrs[k] = String(v); if (k.startsWith('data-')) this.dataset[k.slice(5).replace(/-(\w)/g, (_, c) => c.toUpperCase())] = String(v); }
  getAttribute(k) { return this.attrs[k] ?? null; }
  addEventListener(type, fn) { (this.listeners[type] ??= []).push(fn); }
  removeEventListener() {}
  focus() { document.activeElement = this; }
  setSelectionRange() {}
  contains(n) { for (let x = n; x; x = x.parentNode) if (x === this) return true; return false; }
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
      if (m[2] && !this.className.split(/\s+/).includes(m[2])) return false;
      if (m[3]) { const v = this.getAttribute(m[3]); if (v === null || (m[4] !== undefined && v !== m[4])) return false; }
    }
    return any;
  }
  querySelectorAll(sel, out = []) { for (const c of this.children) if (c instanceof FakeElement) { if (c.matches(sel)) out.push(c); c.querySelectorAll(sel, out); } return out; }
  querySelector(sel) { return this.querySelectorAll(sel)[0] ?? null; }
  click() { this.fire('click', {}); }
  /** A bubbling event: the element, its parents, then the document. */
  fire(type, init) {
    const e = { type, target: this, stopped: false, prevented: false, ...init, preventDefault() { this.prevented = true; }, stopPropagation() { this.stopped = true; } };
    for (let n = this; n && !e.stopped; n = n.parentNode) for (const fn of n.listeners[type] ?? []) fn(e);
    if (!e.stopped) for (const fn of docListeners[type] ?? []) fn(e);
    return e;
  }
}

const docListeners = {};
globalThis.Node = FakeNode;
globalThis.CSS = { escape: s => s };
globalThis.document = {
  createElement: t => new FakeElement(t),
  createElementNS: (_ns, t) => new FakeElement(t),
  createTextNode: t => new FakeText(t),
  addEventListener: (t, fn) => { (docListeners[t] ??= []).push(fn); },
  removeEventListener: (t, fn) => { docListeners[t] = (docListeners[t] ?? []).filter(f => f !== fn); },
  activeElement: null,
};
const mem = new Map();
globalThis.localStorage = { getItem: x => mem.get(x) ?? null, setItem: (x, v) => mem.set(x, v) };

const [, , scenario, jsDir] = process.argv;
const { pathToFileURL } = await import('node:url');
const { join } = await import('node:path');
const { projectSwitch } = await import(pathToFileURL(join(jsDir, 'projectswitch.js')).href);
const k = await import(pathToFileURL(join(jsDir, 'projectswitchkeys.js')).href);

const projects = [
  { key: 'dev', displayName: 'Autopilot', taskSource: 'local' },
  { key: 'shop-site', displayName: 'Shop', taskSource: 'azure-devops' },
  { key: 'blog', displayName: 'Blog', taskSource: 'local' },
];
const picked = [];
const host = new FakeElement('div');
const sw = projectSwitch(host, { onPick: key => picked.push(key), onAdd: () => picked.push('ADD'), loadCounts: async key => ({ inbox: key === 'shop-site' ? 3 : 1, running: key === 'dev' ? 2 : 0 }) });
sw.update(projects, 'shop-site');
const button = host.querySelector('.ps-btn');
const pop = host.querySelector('.ps-pop');
const tick = async () => { for (let i = 0; i < 10; i++) await new Promise(r => setImmediate(r)); };
const rows = () => pop.querySelectorAll('[role="option"]');
const key = (el, name) => el.fire('keydown', { key: name });

if (scenario === 'popover') {
  const closedExpanded = button.getAttribute('aria-expanded');
  const closedHidden = pop.hidden;
  button.click();
  await tick();
  const openExpanded = button.getAttribute('aria-expanded');
  const openHidden = pop.hidden;
  const checks = rows().map(r => ({ name: r.querySelector('.ps-name').textContent, selected: r.getAttribute('aria-selected'), check: r.querySelector('.ps-check').textContent }));
  const counts = rows().map(r => [r.querySelector('.ps-inbox').textContent, r.querySelector('.ps-running').textContent]);
  const focusedOnOpen = document.activeElement.dataset.key;
  key(document.activeElement, 'ArrowDown');
  const afterDown = document.activeElement.dataset.key;
  key(document.activeElement, 'Enter');
  const pickedByEnter = [...picked];
  const closedByEnter = pop.hidden;
  button.click();
  key(document.activeElement, 'Escape');
  const escHidden = pop.hidden;
  const escExpanded = button.getAttribute('aria-expanded');
  const escFocus = document.activeElement === button;
  const addInList = pop.querySelectorAll('[role="option"]').some(r => r.textContent.includes('Add project'));
  const addIsButton = pop.querySelector('.ps-add').tagName;
  const dividerBeforeAdd = pop.children.map(c => c.className).join('|');
  const placeholder = button.textContent;
  console.log(JSON.stringify({
    closedExpanded, closedHidden, openExpanded, openHidden, checks, counts, focusedOnOpen, afterDown, pickedByEnter, closedByEnter,
    escHidden, escExpanded, escFocus, addInList, addIsButton, dividerBeforeAdd, placeholder, role: pop.getAttribute('role'),
    listRole: pop.querySelector('.ps-list').getAttribute('role'), haspopup: button.getAttribute('aria-haspopup'),
  }));
}

if (scenario === 'shortcut') {
  for (const fn of docListeners.keydown ?? []) fn({ key: 'k', ctrlKey: true, preventDefault() {}, stopPropagation() {} });
  const ctrlKOpened = !pop.hidden; // Ctrl+K belongs to the command palette (task 675)
  for (const fn of docListeners.keydown ?? []) fn({ key: 'p', altKey: true, preventDefault() {}, stopPropagation() {} });
  const opened = !pop.hidden;
  for (const fn of docListeners.keydown ?? []) fn({ key: 'p', altKey: true, preventDefault() {}, stopPropagation() {} });
  console.log(JSON.stringify({ ctrlKOpened, opened, closedAgain: pop.hidden }));
}

if (scenario === 'startup') {
  const store = { getItem: x => mem.get(x) ?? null, setItem: (x, v) => mem.set(x, v) };
  const none = k.startRedirect('', store, projects);
  k.rememberProject(store, 'shop-site');
  const bare = k.startRedirect('', store, projects);
  const withHash = k.startRedirect('#/projects', store, projects);
  k.rememberProject(store, 'gone');
  const gone = k.startRedirect('', store, projects);
  console.log(JSON.stringify({ none, bare, withHash, gone }));
}

if (scenario === 'slowcount') {
  // The Azure DevOps project never answers; the other rows must show their numbers anyway.
  const slowHost = new FakeElement('div');
  const slow = projectSwitch(slowHost, { onPick() {}, onAdd() {}, loadCounts: key => key === 'shop-site' ? new Promise(() => {}) : Promise.resolve({ inbox: key === 'dev' ? 4 : 5, running: 1 }) });
  slow.update(projects, 'dev');
  slowHost.querySelector('.ps-btn').click();
  await tick();
  const shown = slowHost.querySelectorAll('[role="option"]').map(r => [r.getAttribute('data-key'), r.querySelector('.ps-inbox').textContent, r.querySelector('.ps-running').textContent]);
  console.log(JSON.stringify({ shown }));
}
