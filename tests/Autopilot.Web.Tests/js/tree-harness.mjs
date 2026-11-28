// Runs the real wwwroot/js/tree.js against a tiny fake DOM. Usage: node tree-harness.mjs <scenario>
// Prints one JSON object (the facts of the scenario) on stdout; SharedTreeBehaviourTests asserts on it.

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
};

const [, , scenario, srcDir] = process.argv;
const tree = await import(new URL('tree.js', 'file:///' + srcDir.replace(/\\/g, '/') + '/').href);

const counts = (done, inProgress, needsYou, notStarted) => ({ done, inProgress, needsYou, notStarted });
const task = (id, title, status = 'not started', extra = {}) => ({ id, title, status, children: [], ...extra });
const group = (id, title, children, c = counts(0, 0, 0, children.length)) => ({ id, title, status: 'not started', counts: c, children });
const memoryStorage = () => { const m = new Map(); return { getItem: k => m.get(k) ?? null, setItem: (k, v) => m.set(k, v), raw: m }; };
const rowsOf = box => box.querySelectorAll('.tree-row');
const kinds = row => row.children.map(c => c.className.split(/\s+/).find(x => /^tree-(handle|chevron|icon-|title|count|dot|tag|menu-btn)/.test(x)) ?? c.className);
const baseOpts = (nodes, extra = {}) => ({ nodes, expanded: tree.expandedStore('k', memoryStorage()), onSelect() {}, onMove() {}, ...extra });

let result;
switch (scenario) {
  case 'anatomy': {
    const nodes = [group(1, 'Group one', [task(2, 'Task two', 'done')], counts(1, 0, 0, 0))];
    const box = new FakeElement('div');
    tree.renderTree(box, baseOpts(nodes));
    const [g, t] = rowsOf(box);
    result = {
      legend: box.querySelector('.tree-legend')?.textContent,
      legendFirst: box.children[0].className,
      group: kinds(g), groupTitle: g.querySelector('.tree-title').textContent, groupCount: g.querySelector('.tree-count').textContent,
      task: kinds(t), taskTitle: t.querySelector('.tree-title').textContent, taskDepth: t.dataset.depth,
      rowIds: rowsOf(box).map(r => r.dataset.id),
    };
    break;
  }
  case 'dots': {
    const nodes = [task(1, 'a', 'done'), task(2, 'b', 'in progress'), task(3, 'c', 'needs you'), task(4, 'd', 'not started'),
      task(5, 'e', 'not started', { parked: true, dependsOn: ['3', '4'] })];
    const box = new FakeElement('div');
    tree.renderTree(box, baseOpts(nodes));
    const rows = rowsOf(box);
    result = {
      dots: rows.map(r => r.querySelector('.tree-dot').className),
      parked: rows[4].querySelector('.tag-parked')?.textContent,
      depends: rows[4].querySelector('.tag-depends')?.textContent,
      plainHasTags: rows[0].querySelector('.tree-tag') !== null,
      fn: ['done', 'in progress', 'needs you', 'not started', 'x'].map(tree.dotClass),
    };
    break;
  }
  case 'expand': {
    const storage = memoryStorage();
    const nodes = [group(1, 'G', [task(2, 'child')])];
    const box = new FakeElement('div');
    const opts = () => baseOpts(nodes, { expanded: tree.expandedStore('autopilot.test', storage) });
    tree.renderTree(box, opts());
    const before = rowsOf(box).length;
    box.querySelector('.tree-chevron').fire('click');   // collapse: repaints into the same box
    const collapsed = rowsOf(box).length;
    const saved = storage.raw.get('autopilot.test');
    const again = new FakeElement('div');
    tree.renderTree(again, opts());                       // a new render with a new store reads the saved state
    const restored = rowsOf(again).length;
    again.querySelector('.tree-chevron').fire('click');   // expand
    result = { before, collapsed, saved, restored, afterExpand: rowsOf(again).length, savedAfterExpand: storage.raw.get('autopilot.test') };
    break;
  }
  case 'drop': {
    const nodes = [group(1, 'Outer', [group(2, 'Inner', [task(3, 'deep')]), task(4, 'leaf')]), task(5, 'loose')];
    const moves = [];
    const box = new FakeElement('div');
    tree.renderTree(box, baseOpts(nodes, { onMove: (id, parent) => moves.push([String(id), parent]) }));
    const row = id => rowsOf(box).find(r => r.dataset.id === String(id));
    const drop = (target, dragged) => target.fire('drop', { dataTransfer: { getData: () => String(dragged) } });
    drop(row(1), 5);                                          // task onto a group
    drop(row(2), 4);                                          // task onto a nested group
    drop(box.querySelector('.tree-root-drop'), 3);            // onto the root
    drop(row(1), 1);                                          // onto itself: nothing
    drop(row(2), 1);                                          // group into its own child: nothing
    drop(row(2), 2);                                          // group into itself: nothing
    const start = row(5).fire('dragstart', { dataTransfer: { setData(k, v) { this.v = v; }, effectAllowed: '' } });
    const menuMoves = [];
    const box2 = new FakeElement('div');
    tree.renderTree(box2, baseOpts(nodes, { onMove: (id, parent) => menuMoves.push([String(id), parent]) }));
    const btn = rowsOf(box2).find(r => r.dataset.id === '1').querySelector('.tree-menu-btn');
    btn.fire('click', { currentTarget: btn, stopPropagation() {} });
    const picker = box2.querySelector('.tree-menu').children[0];
    const options = picker.children.map(o => o.value);
    picker.value = 'root';
    picker.fire('change');
    result = {
      moves, draggable: rowsOf(box).every(r => r.attrs.draggable === 'true'), dragStarted: start.dataTransfer.v,
      canMove: [tree.canMoveTo(nodes, 1, 2), tree.canMoveTo(nodes, 1, 1), tree.canMoveTo(nodes, 4, 2), tree.canMoveTo(nodes, 2, null)],
      hasMenuBtn: rowsOf(box).every(r => r.querySelector('.tree-menu-btn') !== null), options, menuMoves,
    };
    break;
  }
  default: throw new Error('unknown scenario ' + scenario);
}
console.log(JSON.stringify(result));
