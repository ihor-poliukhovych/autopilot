// Runs the real 'Changed lines' section (linecomments.js) against a small fake DOM and a fake server (task 213).
// Usage: node linecomments-harness.mjs <scenario> <js folder>. Prints one JSON object.
import { pathToFileURL } from 'node:url';
import { join } from 'node:path';
import { FakeNode, FakeText, FakeElement } from './fakedom.mjs';

const [, , scenario, jsDir] = process.argv;

globalThis.Node = FakeNode;
const toasts = new FakeElement('div');
const askDialog = new FakeElement('dialog');
globalThis.document = {
  body: new FakeElement('body'),
  createElement: t => new FakeElement(t),
  createTextNode: t => new FakeText(t),
  getElementById: id => (id === 'toasts' ? toasts : id === 'dialog' ? askDialog : null),
  addEventListener() {}, removeEventListener() {},
  hidden: false,
  activeElement: null,
};
document.body.parentNode = null;
document.body.append(askDialog);

// The 10 s read is run by hand, so the scenarios control when it happens.
const intervals = [];
globalThis.setInterval = fn => { intervals.push(fn); return intervals.length; };
globalThis.clearInterval = () => {};

const diff = {
  runId: 7, branch: 'autopilot/5', baseBranch: 'main', added: 1, removed: 1,
  files: [{
    path: 'src/A.cs', oldPath: 'src/A.cs', added: 1, removed: 1,
    hunks: [{ header: '@@ -1,3 +1,3 @@', lines: [
      { kind: 'context', oldNumber: 1, newNumber: 1, text: 'one' },
      { kind: 'del', oldNumber: 2, newNumber: null, text: 'two' },
      { kind: 'add', oldNumber: null, newNumber: 2, text: 'TWO' },
    ] }],
  }],
};
const server = {
  state: { comments: [], mirror: { enabled: false, pullRequestId: null }, active: null, busy: false },
  calls: [],
  nextId: 1,
};
const comment = (over = {}) => ({ id: 'c' + server.nextId++, taskId: '5', runId: 7, file: 'src/A.cs', side: 'new', line: 2, text: 'Use a constant.', author: 'me', createdAt: '2026-12-03T10:00:00Z',
  mirrorStatus: null, mirrorError: null, pullRequestId: null, reworkJobId: null, ...over });

globalThis.fetch = async (url, options) => {
  const path = String(url).replace('/api/projects/demo', '');
  const method = options.method;
  const body = options.body ? JSON.parse(options.body) : null;
  server.calls.push({ method, path, body });
  const reply = (data, status = 200) => ({ ok: status < 300, status, headers: { get: () => null }, text: async () => (data === null ? '' : JSON.stringify(data)) });
  if (method === 'GET' && path.endsWith('/diff-lines')) return reply(diff);
  if (method === 'GET' && path.includes('/rework-state')) return reply(server.state);
  if (method === 'POST' && path.endsWith('/line-comments')) {
    const saved = comment({ file: body.file, side: body.side, line: body.line, text: body.text.trim() });
    server.state = { ...server.state, comments: [...server.state.comments, saved] };
    return reply(saved, 201);
  }
  if (method === 'POST' && path.endsWith('/mirror')) {
    const id = path.split('/').at(-2);
    const sent = { ...server.state.comments.find(c => c.id === id), mirrorStatus: 'sent', mirrorError: null, pullRequestId: 22 };
    server.state = { ...server.state, comments: server.state.comments.map(c => c.id === id ? sent : c) };
    return reply(sent);
  }
  if (method === 'PUT' && path.includes('/line-comments/')) {
    const id = path.split('/').at(-1);
    const edited = { ...server.state.comments.find(c => c.id === id), text: body.text.trim() };
    server.state = { ...server.state, comments: server.state.comments.map(c => c.id === id ? edited : c) };
    return reply(edited);
  }
  if (method === 'DELETE') {
    const id = path.split('/').at(-1);
    server.state = { ...server.state, comments: server.state.comments.filter(c => c.id !== id) };
    return reply(null, 204);
  }
  if (method === 'POST' && path.endsWith('/rework')) {
    server.state = { ...server.state, comments: server.state.comments.map(c => body.commentIds.includes(c.id) ? { ...c, reworkJobId: 'j1' } : c),
      active: { jobId: 'j1', kind: 'implement', step: 'Implement' }, busy: true };
    return reply({ id: 'j1' }, 202);
  }
  return reply({ error: 'unexpected ' + method + ' ' + path }, 500);
};

const m = await import(pathToFileURL(join(jsDir, 'linecomments.js')).href);
const nb = await import(pathToFileURL(join(jsDir, 'nextbar.js')).href);
const wait = () => new Promise(r => setTimeout(r, 15));
const mount = async () => {
  const root = m.changedLines('demo', { id: 7, workItemId: '5' });
  document.body.append(root);
  await wait();
  return root;
};
const q = (root, part) => root.querySelector(`[data-part="${part}"]`);
const all = (root, sel) => root.querySelectorAll(sel);
const action = (root, name) => root.querySelector(`[data-action="${name}"]`);
const plusOf = (root, side, line) => all(root, '[data-action="lc-add"]').find(b => b.getAttribute('data-key') === m.lineKey('src/A.cs', side, line));
const typeInto = (area, text) => { area.value = text; area.fire('input', {}); };

if (scenario === 'empty') {
  const root = await mount();
  console.log(JSON.stringify({
    title: root.querySelector('h4').textContent,
    empty: q(root, 'lc-empty')?.textContent,
    count: root.querySelector('.lc-count').textContent,
    reworkButton: !!action(root, 'lc-rework'),
    localNote: q(root, 'lc-local-note')?.textContent,
    plusLabels: all(root, '[data-action="lc-add"]').map(b => b.getAttribute('aria-label')),
  }));
}

if (scenario === 'flow') {
  const root = await mount();
  const plus = plusOf(root, 'old', 2);
  plus.click();
  await wait();
  const editor = q(root, 'lc-editor');
  const area = editor.querySelector('textarea');
  const save = action(root, 'lc-save');
  const saveDisabledEmpty = save.disabled;
  typeInto(area, '   ');
  const saveDisabledBlank = action(root, 'lc-save').disabled;
  typeInto(area, 'Keep the old name.');
  const saveEnabled = !action(root, 'lc-save').disabled;
  area.fire('keydown', { key: 'Enter', ctrlKey: true });
  await wait();
  const posted = server.calls.find(c => c.method === 'POST' && c.path.endsWith('/line-comments'));
  const card = q(root, 'lc-comment');
  const focusOnPlus = document.activeElement === plusOf(root, 'old', 2);
  // "Start rework" is the next-step bar's (task 853): the section tells it the pending comments, the bar opens this dialog.
  const pendingSeen = nb.knownPending('5').map(c => c.text);
  const trigger = new FakeElement('button');
  document.body.append(trigger);
  const countAfterSave = root.querySelector('.lc-count').textContent;
  const reworkCallsBeforeConfirm = server.calls.filter(c => c.path.endsWith('/rework')).length;

  const cancelled = m.reworkDialog({ key: 'demo', taskId: '5', list: nb.knownPending('5'), trigger });
  await wait();
  const dialog = askDialog;
  const cancel = dialog.querySelector('[data-action="lc-confirm-cancel"]');
  const dialogInfo = {
    open: dialog.open, role: dialog.getAttribute('aria-modal'), labelledBy: dialog.getAttribute('aria-labelledby'),
    title: dialog.querySelector('h2').textContent, items: dialog.querySelectorAll('li').map(li => li.textContent),
    focusOnCancel: document.activeElement === cancel,
  };
  // Escape (the dialog's cancel event) starts nothing, keeps the comment and puts the focus back on the bar's button.
  dialog.fire('cancel', {});
  await wait();
  const afterEscape = {
    open: dialog.open, reworkCalls: server.calls.filter(c => c.path.endsWith('/rework')).length,
    commentKept: server.state.comments.length, focusBack: document.activeElement === trigger, result: await cancelled,
  };

  const started = m.reworkDialog({ key: 'demo', taskId: '5', list: nb.knownPending('5'), trigger });
  await wait();
  askDialog.querySelector('[data-action="lc-confirm-start"]').click();
  const job = await started;
  const rework = server.calls.find(c => c.path.endsWith('/rework'));
  // The section's 10 s read shows the run and locks the comment.
  for (const f of intervals) f();
  await wait();
  console.log(JSON.stringify({
    saveDisabledEmpty, saveDisabledBlank, saveEnabled,
    posted: posted && posted.body, cardText: card.textContent, focusOnPlus, pendingSeen, countAfterSave, reworkCallsBeforeConfirm,
    dialogInfo, afterEscape, job,
    rework: rework && rework.body, reworkCalls: server.calls.filter(c => c.path.endsWith('/rework')).length,
    dialogOpenAfterStart: askDialog.open,
    barAfter: q(root, 'lc-bar').textContent,
    pendingAfter: nb.knownPending('5').length,
    lockedBadge: q(root, 'lc-comment').textContent,
    lockedActions: all(q(root, 'lc-comment'), 'button').length,
  }));
}

if (scenario === 'mirror') {
  server.state = { ...server.state, mirror: { enabled: true, pullRequestId: 22 },
    comments: [comment({ mirrorStatus: 'failed', mirrorError: '401 from Azure DevOps' }), comment({ line: 1, side: 'new', mirrorStatus: 'sent', pullRequestId: 22, text: 'Other.' })] };
  const root = await mount();
  const bad = root.querySelector('[data-status="bad"]');
  const ok = root.querySelector('[data-status="ok"]');
  const before = {
    bar: q(root, 'lc-bar').textContent,
    localNote: !!q(root, 'lc-local-note'),
    badText: bad.textContent, badActions: all(bad, 'button').map(b => b.textContent),
    okText: ok.textContent,
  };
  action(bad, 'lc-resend').click();
  await wait();
  console.log(JSON.stringify({ ...before, mirrorCall: server.calls.find(c => c.path.endsWith('/mirror')), after: all(root, '[data-part="lc-comment"]').map(c => c.getAttribute('data-status')) }));
}

if (scenario === 'busy') {
  server.state = { ...server.state, busy: true, active: { jobId: 'j9', kind: 'implement', step: 'Gate' }, comments: [comment()] };
  const root = await mount();
  console.log(JSON.stringify({ button: !!action(root, 'lc-rework'), pending: nb.knownPending('5').length, bar: q(root, 'lc-bar').textContent }));
}

if (scenario === 'locked') {
  server.state = { ...server.state, comments: [comment({ reworkJobId: 'j3' }), comment({ line: 1, text: 'Open one.' })] };
  const root = await mount();
  const locked = root.querySelector('[data-status="run"]');
  const open = root.querySelector('[data-status="local"]');
  console.log(JSON.stringify({
    lockedText: locked.textContent, lockedButtons: all(locked, 'button').length,
    openButtons: all(open, 'button').map(b => b.textContent),
    count: root.querySelector('.lc-count').textContent,
  }));
}

if (scenario === 'edit-delete') {
  server.state = { ...server.state, comments: [comment()] };
  const root = await mount();
  action(root, 'lc-edit').click();
  await wait();
  const area = q(root, 'lc-editor').querySelector('textarea');
  const startText = area.value;
  typeInto(area, 'Use a named constant.');
  action(root, 'lc-save').click();
  await wait();
  const edited = q(root, 'lc-comment').textContent;
  action(root, 'lc-delete').click();
  await wait();
  console.log(JSON.stringify({
    startText, edited, put: server.calls.find(c => c.method === 'PUT')?.body,
    deleteCall: server.calls.some(c => c.method === 'DELETE'), left: all(root, '[data-part="lc-comment"]').length,
  }));
}

if (scenario === 'refresh-keeps-editor') {
  const root = await mount();
  plusOf(root, 'new', 2).click();
  await wait();
  const area = q(root, 'lc-editor').querySelector('textarea');
  typeInto(area, 'half typed');
  // Another tab saved a comment: the 10 s read sees it, but the open editor and its text stay.
  server.state = { ...server.state, comments: [comment({ line: 1, text: 'From elsewhere.' })] };
  await intervals[0]();
  await wait();
  const sameEditor = q(root, 'lc-editor')?.querySelector('textarea') === area;
  console.log(JSON.stringify({ sameEditor, text: area.value, cards: all(root, '[data-part="lc-comment"]').length }));
}

if (scenario === 'error') {
  const failing = globalThis.fetch;
  globalThis.fetch = async (url, options) => String(url).endsWith('/diff-lines')
    ? { ok: false, status: 409, headers: { get: () => null }, text: async () => JSON.stringify({ error: 'The branch cannot be read.' }) }
    : failing(url, options);
  const root = await mount();
  console.log(JSON.stringify({ banner: root.querySelector('.banner.bad')?.textContent, retry: !!action(root, 'lc-retry'), files: all(root, '.lc-file').length }));
}

if (scenario === 'helpers') {
  const c = (over = {}) => ({ reworkJobId: null, mirrorStatus: null, ...over });
  console.log(JSON.stringify({
    statuses: [c(), c({ mirrorStatus: 'sent' }), c({ mirrorStatus: 'failed' }), c({ mirrorStatus: 'failed', reworkJobId: 'j' })].map(m.statusOf),
    pending: m.pendingOf([c(), c({ reworkJobId: 'j' }), c()]).length,
    canStart: [m.canStartRework([], false), m.canStartRework([c()], false), m.canStartRework([c()], true), m.canStartRework([c({ reworkJobId: 'j' })], false)],
    anchors: [m.anchorOf({ kind: 'del', oldNumber: 4, newNumber: null }), m.anchorOf({ kind: 'add', oldNumber: null, newNumber: 5 }), m.anchorOf({ kind: 'context', oldNumber: 6, newNumber: 7 })],
  }));
}
