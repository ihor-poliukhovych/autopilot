// A small fake DOM shared by the Node harnesses of the Pool page (classes only; the harness installs the globals).
export class FakeNode {
  constructor() { this.parentNode = null; }
  remove() { if (this.parentNode) this.parentNode.children = this.parentNode.children.filter(c => c !== this); this.parentNode = null; }
}
export class FakeText extends FakeNode {
  constructor(text) { super(); this.text = String(text); }
  get textContent() { return this.text; }
}
export class FakeElement extends FakeNode {
  constructor(tag) {
    super();
    this.tagName = String(tag).toUpperCase(); this.children = []; this.attrs = {}; this.listeners = {}; this.style = { cssText: '', setProperty() {} };
    this.className = ''; this.value = ''; this.dataset = {}; this.open = false; this.disabled = false; this.checked = false;
  }
  get offsetWidth() { return 0; }
  get classList() {
    const el = this;
    return { toggle(name, on) { const set = new Set(el.className.split(/\s+/).filter(Boolean)); if (on) set.add(name); else set.delete(name); el.className = [...set].join(' '); } };
  }
  get hidden() { return 'hidden' in this.attrs; }
  set hidden(v) { if (v) this.attrs.hidden = ''; else delete this.attrs.hidden; }
  get isConnected() { for (let n = this; n; n = n.parentNode) if (n === document.body) return true; return false; }
  get textContent() { return this.children.map(c => c.textContent).join(''); }
  set textContent(v) { this.replaceChildren(String(v)); }
  get id() { return this.attrs.id ?? ''; }
  setAttribute(k, v) { this.attrs[k] = String(v); }
  getAttribute(k) { return this.attrs[k] ?? null; }
  removeAttribute(k) { delete this.attrs[k]; }
  addEventListener(type, fn) { (this.listeners[type] ??= []).push(fn); }
  focus() { document.activeElement = this; }
  contains(n) { for (let x = n; x; x = x.parentNode) if (x === this) return true; return false; }
  closest(sel) { for (let n = this; n instanceof FakeElement; n = n.parentNode) if (n.matches(sel)) return n; return null; }
  append(...items) {
    for (const item of items) {
      const node = item instanceof FakeNode ? item : new FakeText(item);
      node.remove(); node.parentNode = this; this.children.push(node);
    }
  }
  replaceWith(next) {
    const parent = this.parentNode; if (!parent) return;
    const at = parent.children.indexOf(this);
    next.remove(); next.parentNode = parent; parent.children.splice(at, 1, next); this.parentNode = null;
  }
  replaceChildren(...items) { for (const c of this.children) c.parentNode = null; this.children = []; this.append(...items); }
  showModal() { this.open = true; }
  close() { this.open = false; }
  matches(selector) {
    return selector.split(',').some(sel => {
      sel = sel.replace(/:not\([^)]*\)/g, '').trim();
      const re = /([a-zA-Z][\w-]*)|\.([\w-]+)|#([\w-]+)|\[([\w-]+)(?:="([^"]*)")?\]/g;
      let m; let any = false;
      while ((m = re.exec(sel))) {
        any = true;
        if (m[1] && this.tagName !== m[1].toUpperCase()) return false;
        if (m[2] && !this.className.split(/\s+/).includes(m[2])) return false;
        if (m[3] && this.attrs.id !== m[3]) return false;
        if (m[4]) { const v = this.getAttribute(m[4]); if (v === null || (m[5] !== undefined && v !== m[5])) return false; }
      }
      return any;
    });
  }
  querySelectorAll(sel, out = []) { for (const c of this.children) if (c instanceof FakeElement) { if (c.matches(sel)) out.push(c); c.querySelectorAll(sel, out); } return out; }
  querySelector(sel) { return this.querySelectorAll(sel)[0] ?? null; }
  click() { this.fire('click', {}); }
  fire(type, init) {
    const e = { type, target: this, stopped: false, prevented: false, ...init, preventDefault() { this.prevented = true; }, stopPropagation() { this.stopped = true; } };
    for (let n = this; n && !e.stopped; n = n.parentNode) for (const fn of n.listeners?.[type] ?? []) fn(e);
    return e;
  }
}
