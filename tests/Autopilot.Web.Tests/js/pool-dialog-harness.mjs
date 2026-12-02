// Runs the real pool settings dialog (pooleditor.js) with the real settings fields (poolunattended.js) against a small
// fake DOM. Usage: node pool-dialog-harness.mjs <scenario> <js folder>. Prints one JSON object. (#618)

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

globalThis.Node = FakeNode;
globalThis.CSS = { escape: s => s };
const liveSlot = new FakeElement('div'); // the header slot of the live indicator (task 654)
globalThis.document = {
  body: new FakeElement('body'),
  createElement: t => new FakeElement(t),
  createTextNode: t => new FakeText(t),
  createElementNS: (ns, t) => new FakeElement(t),
  getElementById: id => (id === 'toasts' ? toasts : id === 'dialog' ? askDialog : id === 'header-live' ? liveSlot : null),
  addEventListener() {}, removeEventListener() {},
  hidden: false,
  activeElement: null,
};
const toasts = new FakeElement('div');
const askDialog = new FakeElement('dialog'); // the page's shared confirm dialog (dom.js ask)
document.body.parentNode = null;

const sent = [];
let failNext = null;
const settings = { concurrency: 1, maxConcurrency: 4, overlap: 'off', serialPaths: [], unattended: false, masterEnabled: false, maxAgentRuns: 0, stopAtUsagePercent: 80, integrationEnabled: true, selfCheckMinutes: 20, alwaysAsk: ['secrets', 'paid'], defaults: {} };
// The server of the real Pool page scenarios: `server.settings` is what the page reads on every refresh.
const server = { settings: { ...settings }, reads: 0, schedule: { set: false }, scheduleCalls: 0 };
const pageStatus = () => ({
  status: 'Idle', subStatus: '', busy: false, pause: null, queue: [], slots: [], parked: [], settings: server.settings,
  integration: { enabled: true, baseBranch: 'main', branch: null }, agentRunsToday: 0, waitCounts: {}, events: [],
});
globalThis.fetch = async (url, options) => {
  const path = String(url).split('?')[0];
  let body = options.method === 'GET' ? (path.endsWith('/schedule') ? { set: false } : { settings, integration: { enabled: true, baseBranch: 'main', branch: null } }) : null;
  if (scenario.startsWith('page-') && options.method === 'GET') {
    if (path.endsWith('/pool')) { server.reads++; body = []; }
    else if (path.endsWith('/pool/status')) body = pageStatus();
    else if (path.endsWith('/pool/tasks')) body = { counts: {} };
    else if (path.endsWith('/pool/models')) body = { model: '', effort: '', knownModels: [], efforts: [], roles: [], problems: [] };
    else if (path.endsWith('/autopilot-mode')) body = { enabled: false, stayHuman: ['secrets', 'paid'] };
    else if (path.endsWith('/schedule')) body = server.schedule;
    else body = { settings: server.settings, integration: { enabled: true, baseBranch: 'main', branch: null } };
  }
  // The schedule lives on the fake server, so a repaint after "Review and schedule" or "Cancel the run" reads the new state.
  if (scenario.startsWith('page-') && path.endsWith('/schedule/plan') && options.method === 'POST') body = { summary: 'Every day at 02:00.', timeZone: 'UTC' };
  else if (scenario.startsWith('page-') && path.endsWith('/schedule') && options.method === 'POST') {
    server.scheduleCalls++;
    server.schedule = { set: true, plan: { when: 'every day 02:00', until: null, limit: null, unattended: false }, next: null, installedInOs: true };
  } else if (scenario.startsWith('page-') && path.endsWith('/schedule') && options.method === 'DELETE') { server.scheduleCalls++; server.schedule = { set: false }; }
  if (options.method === 'PUT') {
    if (failNext) { const text = failNext; failNext = null; return { ok: false, status: 400, headers: { get: () => null }, text: async () => JSON.stringify({ error: text }) }; }
    sent.push(JSON.parse(options.body));
    if (scenario.startsWith('page-')) Object.assign(server.settings, JSON.parse(options.body));
  }
  return { ok: true, status: 200, headers: { get: () => null }, text: async () => JSON.stringify(body ?? {}) };
};

const [, , scenario, jsDir] = process.argv;
const { pathToFileURL } = await import('node:url');
const { join } = await import('node:path');
const load = f => import(pathToFileURL(join(jsDir, f)).href);
const unattended = await load('poolunattended.js');
const editor = await load('pooleditor.js');
const { put } = await load('api.js');

const byId = id => document.body.querySelector('#' + id);
const tick = async () => { for (let i = 0; i < 10; i++) await new Promise(r => setImmediate(r)); };

// The card behind the dialog and its Change button, redrawn by the live refresh like factsView does.
const card = new FakeElement('section');
document.body.append(card);
const drawCard = () => { card.replaceChildren(); const b = new FakeElement('button'); b.setAttribute('data-part', 'pool-change'); card.append(b); return b; };
let change = drawCard();
let discardAsked = 0;
let discardAnswer = false;
let dialog = null;
let session = null;
let refreshed = 0;

async function openDialog() {
  change.focus();
  session = await unattended.render({ key: 'demo', reload: async () => {}, onSubmit: () => dialog.submit() });
  dialog = editor.openSettingsDialog({
    content: [session.element],
    isDirty: () => session.dirty(),
    returnFocus: () => card.querySelector('[data-part="pool-change"]'),
    onClose: async () => { refreshed++; change = drawCard(); },
    discard: async () => { discardAsked++; return discardAnswer; },
    save: async () => editor.saveSession(session, c => put('/projects/demo/pool/settings', c)),
  });
  await tick();
}
const part = name => dialog.element.querySelector(`[data-part="${name}"]`);
const errorsText = () => dialog.element.querySelector('#pool-dlg-errors').textContent;
const isErrorsHidden = () => dialog.element.querySelector('#pool-dlg-errors').hidden;
const setNumber = (id, value) => { const i = byId(id); i.value = value; i.fire('input', {}); };

if (scenario === 'open') {
  await openDialog();
  const ids = ['set-concurrency', 'set-overlap', 'set-unattended', 'set-master', 'set-max-runs', 'set-stop-at', 'set-integration', 'set-selfcheck'];
  console.log(JSON.stringify({
    role: dialog.element.getAttribute('role'), modal: dialog.element.getAttribute('aria-modal'), open: dialog.element.open,
    inBody: dialog.element.isConnected, ids: ids.map(id => !!byId(id)), hints: ids.map(id => !!byId(id + '-hint')),
    focusInside: dialog.element.contains(document.activeElement), errorsHidden: isErrorsHidden(),
    saveText: part('pool-dlg-save').textContent, closeText: part('pool-dlg-close').textContent,
    hotRowHidden: byId('set-serial-paths').parentNode.parentNode.hidden, sent: sent.length, cardHasEditor: !!card.querySelector('input'),
  }));
}

if (scenario === 'save') {
  await openDialog();
  const radios = byId('set-concurrency').querySelectorAll('input');
  radios[2].checked = true; radios[2].fire('change', {});
  const unattendedBox = byId('set-unattended'); unattendedBox.checked = true; unattendedBox.fire('change', {});
  setNumber('set-max-runs', '12');
  const sentBeforeSave = sent.length;
  part('pool-dlg-save').click();
  await tick();
  console.log(JSON.stringify({ sentBeforeSave, sent, open: dialog.element.open, inBody: dialog.element.isConnected, discardAsked, refreshed, focusOnChange: document.activeElement === change }));
}

if (scenario === 'validation') {
  await openDialog();
  setNumber('set-stop-at', '500');
  part('pool-dlg-save').click();
  await tick();
  const wrong = { sent: sent.length, open: dialog.element.open, errorsHidden: isErrorsHidden(), errors: errorsText(), value: byId('set-stop-at').value };
  setNumber('set-stop-at', '70');
  failNext = 'pool.concurrency must be between 1 and 4.';
  part('pool-dlg-save').click();
  await tick();
  const server = { sent: sent.length, open: dialog.element.open, errors: errorsText(), value: byId('set-stop-at').value };
  part('pool-dlg-save').click();
  await tick();
  console.log(JSON.stringify({ wrong, server, final: { sent, open: dialog.element.open } }));
}

if (scenario === 'close') {
  await openDialog();
  // no changes: Escape (the browser's cancel event) closes at once, no question
  const escape = dialog.element.fire('cancel', {});
  await tick();
  const clean = { open: dialog.element.open, asked: discardAsked, prevented: escape.prevented, focusOnChange: document.activeElement === change };

  await openDialog();
  setNumber('set-max-runs', '9');
  part('pool-dlg-close').click();
  await tick();
  const keepEditing = { open: dialog.element.open, asked: discardAsked, value: byId('set-max-runs').value };
  dialog.element.fire('cancel', {});
  await tick();
  const escapeAsked = { open: dialog.element.open, asked: discardAsked };
  discardAnswer = true;
  part('pool-dlg-close').click();
  await tick();
  console.log(JSON.stringify({ clean, keepEditing, escapeAsked, discarded: { open: dialog.element.open, asked: discardAsked, sent: sent.length, focusOnChange: document.activeElement === change } }));
}

if (scenario === 'refresh') {
  await openDialog();
  setNumber('set-max-runs', '9');
  const radios = byId('set-concurrency').querySelectorAll('input');
  radios[3].checked = true; radios[3].fire('change', {});
  const dialogBefore = dialog.element;
  const inputBefore = byId('set-max-runs');
  // the 10 s live refresh redraws the page parts behind the dialog (the settings card included)
  for (let i = 0; i < 3; i++) change = drawCard();
  await tick();
  console.log(JSON.stringify({
    sameDialog: dialog.element === dialogBefore, open: dialog.element.open, sameInput: byId('set-max-runs') === inputBefore,
    value: byId('set-max-runs').value, dirty: session.dirty(), change: session.collect().change, errors: isErrorsHidden(),
  }));
}

if (scenario === 'trap') {
  await openDialog();
  const items = dialog.element.querySelectorAll('button, input, select, textarea, summary').filter(el => !el.disabled && !el.hidden && !el.closest('[hidden]'));
  const last = items.at(-1); const first = items[0];
  last.focus();
  const forward = dialog.element.fire('keydown', { key: 'Tab', shiftKey: false });
  const toFirst = document.activeElement === first;
  first.focus();
  const back = dialog.element.fire('keydown', { key: 'Tab', shiftKey: true });
  console.log(JSON.stringify({ forward: forward.prevented, toFirst, back: back.prevented, toLast: document.activeElement === last, lastIsSave: last.getAttribute('data-part') }));
}

// ---- the real Pool page (pool.js): Change, the live refresh, Save and Close through the real code paths ----
async function realPage() {
  const poolPage = await load('pool.js');
  const view = new FakeElement('div');
  document.body.append(view);
  const cleanup = await poolPage.render({ view, key: 'demo', rest: [] });
  const find = sel => view.querySelector(sel);
  const dlg = () => document.body.querySelector('#pool-settings-dialog');
  const facts = () => find('[data-part="pool-facts"]').textContent;
  const refreshNow = async () => { liveSlot.querySelector('.refresh').click(); await tick(); };
  return { view, cleanup, find, dlg, facts, refreshNow };
}
const realPart = name => document.body.querySelector('#pool-settings-dialog').querySelector(`[data-part="${name}"]`);

if (scenario === 'page-open') {
  const p = await realPage();
  const before = { dialog: !!p.dlg(), cardEditor: !!p.find('[data-part="pool-facts"]').querySelector('input'), haspopup: p.find('[data-part="pool-change"]').getAttribute('aria-haspopup') };
  p.find('[data-part="pool-change"]').focus();
  p.find('[data-part="pool-change"]').click();
  await tick();
  const d = p.dlg();
  console.log(JSON.stringify({
    before, role: d.getAttribute('role'), modal: d.getAttribute('aria-modal'), open: d.open, focusInside: d.contains(document.activeElement),
    hasFields: !!byId('set-concurrency') && !!byId('set-max-runs') && !!byId('set-stop-at') && !!byId('set-selfcheck'),
    cardEditor: !!p.find('[data-part="pool-facts"]').querySelector('input'),
  }));
  p.cleanup();
}

if (scenario === 'page-refresh') {
  const p = await realPage();
  p.find('[data-part="pool-change"]').focus();
  p.find('[data-part="pool-change"]').click();
  await tick();
  const dialogBefore = p.dlg(); const inputBefore = byId('set-max-runs');
  setNumber('set-max-runs', '9');
  const radios = byId('set-concurrency').querySelectorAll('input');
  radios[3].checked = true; radios[3].fire('change', {});
  // the data changes on the server; the real 10 s read (the live indicator's own refresh) runs while the dialog is open
  server.settings = { ...server.settings, concurrency: 2 };
  const readsBefore = server.reads;
  await p.refreshNow(); await p.refreshNow();
  const during = {
    read: server.reads - readsBefore, sameDialog: p.dlg() === dialogBefore, open: p.dlg().open, sameInput: byId('set-max-runs') === inputBefore,
    value: byId('set-max-runs').value, focusInside: p.dlg().contains(document.activeElement),
    checked: radios[3].checked, card: p.facts(),
  };
  // close without saving: asks, discards, and the card behind shows the newest read; focus is on the new Change button
  const close = realPart('pool-dlg-close');
  close.click();
  await tick();
  const askTitle = askDialog.querySelector('h2')?.textContent ?? null;
  askDialog.querySelector('.row').children.at(-1).click(); // Discard
  await tick();
  console.log(JSON.stringify({
    during, askTitle, afterClose: { gone: !p.dlg(), card: p.facts(), focusOnChange: document.activeElement === p.find('[data-part="pool-change"]') }, sent: sent.length,
  }));
  p.cleanup();
}

if (scenario === 'page-save') {
  const p = await realPage();
  p.find('[data-part="pool-change"]').click();
  await tick();
  setNumber('set-stop-at', '500');
  realPart('pool-dlg-save').click();
  await tick();
  const wrong = { sent: sent.length, open: !!p.dlg() && p.dlg().open, errors: p.dlg().querySelector('#pool-dlg-errors').textContent, errorsHidden: p.dlg().querySelector('#pool-dlg-errors').hidden, value: byId('set-stop-at').value };
  setNumber('set-stop-at', '70');
  failNext = 'pool.concurrency must be between 1 and 4.';
  realPart('pool-dlg-save').click();
  await tick();
  const refused = { sent: sent.length, open: !!p.dlg() && p.dlg().open, errors: p.dlg().querySelector('#pool-dlg-errors').textContent, value: byId('set-stop-at').value };
  realPart('pool-dlg-save').click();
  await tick();
  console.log(JSON.stringify({ wrong, refused, saved: { sent, gone: !p.dlg(), focusOnChange: document.activeElement === p.find('[data-part="pool-change"]'), card: p.facts() } }));
  p.cleanup();
}

// ---- the schedule block inside the open dialog: schedule, then cancel; the draft values stay (#618) ----
if (scenario === 'page-schedule') {
  const p = await realPage();
  p.find('[data-part="pool-change"]').click();
  await tick();
  setNumber('set-max-runs', '9');
  const radios = byId('set-concurrency').querySelectorAll('input');
  radios[3].checked = true; radios[3].fire('change', {});
  const hint = () => byId('set-schedule-hint').textContent;
  const dlgEl = p.dlg();
  const cancelButtons = () => dlgEl.querySelectorAll('button').filter(b => b.textContent === 'Cancel the run').length;
  const answerAsk = async () => { await tick(); askDialog.querySelector('.row').children.at(-1).click(); await tick(); };
  const before = { hint: hint(), cancel: cancelButtons() };
  const reads = server.reads;
  const review = dlgEl.querySelectorAll('button').find(b => b.textContent === 'Review and schedule');
  review.click();
  await answerAsk();
  const scheduled = { hint: hint(), cancel: cancelButtons(), calls: server.scheduleCalls, behindRead: server.reads > reads,
    value: byId('set-max-runs').value, checked: radios[3].checked, open: dlgEl.open };
  const cancel = dlgEl.querySelectorAll('button').find(b => b.textContent === 'Cancel the run');
  cancel.click();
  await answerAsk();
  const cancelled = { hint: hint(), cancel: cancelButtons(), calls: server.scheduleCalls, value: byId('set-max-runs').value, checked: radios[3].checked, open: dlgEl.open, sameDialog: p.dlg() === dlgEl, sent: sent.length };
  console.log(JSON.stringify({ before, scheduled, cancelled }));
  p.cleanup();
}

if (scenario === 'overlap') {
  await openDialog();
  const hotRow = () => byId('set-serial-paths').parentNode.parentNode;
  const before = hotRow().hidden;
  const select = byId('set-overlap'); select.value = 'serial-list'; select.fire('change', {});
  const text = byId('set-serial-paths'); text.value = 'db/migrations\nsrc/a.cs'; text.fire('input', {});
  console.log(JSON.stringify({ before, after: hotRow().hidden, hint: byId('set-overlap-hint').textContent, change: session.collect().change }));
}
