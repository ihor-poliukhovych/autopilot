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
  if (method === 'GET' && path.includes('/runs/7/diff?scope=') || method === 'GET' && path.endsWith('/runs/7/diff')) {
    const id = new URL(path, 'http://x').searchParams.get('scope') || 'whole';
    const only = id === 'whole' ? diff.files : [{ ...diff.files[0], path: 'src/Step.cs', oldPath: 'src/Step.cs' }];
    return reply({ scope: id, scopes: [{ id: 'whole', label: 'Whole branch' }, { id: 'implement', label: 'Implement/Fix' }], diff: 'RAW GIT TEXT', truncated: false, files: only });
  }
  if (method === 'GET' && path.includes('/diff-context?')) {
    const u = new URL(path, 'http://x').searchParams;
    const first = Number(u.get('first')); const last = Number(u.get('last'));
    return reply({ path: u.get('path'), from: first, kind: 'text', total: 60, lines: Array.from({ length: last - first + 1 }, (_, i) => `text ${first + i}`) });
  }
  if (method === 'GET' && path.includes('/diff-file?')) {
    const u = new URL(path, 'http://x').searchParams;
    return reply({ path: u.get('path'), oldPath: u.get('path'), added: 1, removed: 0, hunks: [{ header: '@@ -1,1 +1,2 @@', lines: [{ kind: 'add', oldNumber: null, newNumber: 2, text: 'loaded ' + u.get('path') }] }] });
  }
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
      active: { jobId: 'j1', kind: 'implement', step: 'Build' }, busy: true };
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

if (scenario === 'tap') {
  const draw = async options => {
    const root = m.changedLines('demo', { id: 7, workItemId: '5' }, { layout: 'change', data: diff, ...options });
    document.body.append(root);
    await wait();
    return root;
  };
  const opens = async (phone, selected, options = {}) => {
    globalThis.matchMedia = () => ({ matches: phone });
    globalThis.getSelection = () => ({ toString: () => selected });
    const root = await draw(options);
    const code = root.querySelectorAll('.lc-code')[0];
    root.querySelectorAll('.lc-line')[0].fire('click', { target: code });
    return root.querySelectorAll('.lc-editor').length;
  };
  const typed = async () => {
    globalThis.matchMedia = () => ({ matches: true });
    globalThis.getSelection = () => ({ toString: () => '' });
    const root = await draw({});
    const hint = root.querySelector('[data-part="lc-empty"]')?.textContent ?? null;
    root.querySelectorAll('.lc-plus')[0].click();
    const area = root.querySelector('.lc-text');
    area.value = 'half typed';
    const lines = root.querySelectorAll('.lc-line');
    lines[lines.length - 1].fire('click', { target: root.querySelectorAll('.lc-code')[lines.length - 1] });
    const afterTap = root.querySelector('.lc-text') === area && area.value;
    const pluses = root.querySelectorAll('.lc-plus');
    pluses[pluses.length - 1].click();
    return { afterTap, afterPlus: root.querySelector('.lc-text') === area && area.value, editors: root.querySelectorAll('.lc-editor').length, hint };
  };
  const clearing = async () => {
    globalThis.matchMedia = () => ({ matches: true });
    const root = await draw({});
    const line = root.querySelectorAll('.lc-line')[0];
    const code = root.querySelectorAll('.lc-code')[0];
    globalThis.getSelection = () => ({ toString: () => 'one' });
    line.fire('pointerdown', { target: code });
    globalThis.getSelection = () => ({ toString: () => '' });
    line.fire('click', { target: code });
    return root.querySelectorAll('.lc-editor').length;
  };
  console.log(JSON.stringify({ phone: await opens(true, ''), selecting: await opens(true, 'one'), mouse: await opens(false, ''), readOnly: await opens(true, '', { canComment: false }), clearing: await clearing(), typed: await typed() }));
  process.exit(0);
}

if (scenario === 'change') {
  const file = (path, oldPath, header, lines) => ({ path, oldPath, added: lines.filter(l => l.kind === 'add').length, removed: lines.filter(l => l.kind === 'del').length, hunks: [{ header, lines }] });
  const ln = (kind, o, n, text) => ({ kind, oldNumber: o, newNumber: n, text });
  const data = { files: [
    file('src/A.cs', 'src/A.cs', '@@ -1,2 +1,2 @@', [ln('ctx', 1, 1, 'one'), ln('del', 2, null, 'two'), ln('add', null, 2, 'TWO')]),
    { ...file('src/B.cs', 'src/B.cs', '@@ -0,0 +1,1 @@', [ln('add', null, 1, 'b')]), isNew: true },
    { ...file('src/Old.cs', 'src/Old.cs', '@@ -1,1 +0,0 @@', [ln('del', 1, null, 'gone')]), isDeleted: true },
    file('lib/Moved.cs', 'src/Moved.cs', '@@ -1,1 +1,1 @@', [ln('ctx', 1, 1, 'same')]),
    file('tests/ATests.cs', 'tests/ATests.cs', '@@ -1,1 +1,2 @@', [ln('ctx', 1, 1, 'x'), ln('add', null, 2, 'y')]),
  ] };
  server.state = { ...server.state, comments: [comment()] };
  const root = m.changedLines('demo', { id: 7, workItemId: '5' }, { layout: 'change', data, canComment: true });
  document.body.append(root);
  await wait();
  const boxOf = path => all(root, '.lc-box').find(b => b.getAttribute('data-file') === path);
  const bodyOf = path => boxOf(path).querySelector('.lc-file-body');
  const foldedBefore = all(root, '.lc-box').map(b => [b.getAttribute('data-file'), b.querySelector('.lc-file-body').hidden]);
  const headText = path => boxOf(path).querySelector('.lc-fold').textContent;
  const marks = path => all(boxOf(path), '.lc-mark-chip').map(c => c.textContent);
  const rowsOf = path => all(boxOf(path), '.lc-row').map(r => ({ cls: r.className, nums: all(r, '.lc-no').map(t => t.textContent), mark: r.querySelector('.lc-mark').textContent, code: r.querySelector('.lc-code').textContent }));
  const groups = all(root, '.lc-group').map(g => [g.getAttribute('data-dir'), all(g, '.lc-file-link').map(b => b.getAttribute('data-file'))]);
  const linkText = all(root, '.lc-file-link')[0].textContent;
  const pendingBefore = nb.knownPending('5').length;
  // a click on a file in the list opens a folded box and focuses its head
  all(root, '.lc-file-link').find(b => b.getAttribute('data-file') === 'tests/ATests.cs').click();
  const afterGoto = { hidden: bodyOf('tests/ATests.cs').hidden, focus: document.activeElement === boxOf('tests/ATests.cs').querySelector('.lc-fold'), expanded: boxOf('tests/ATests.cs').querySelector('.lc-fold').getAttribute('aria-expanded') };
  // the head folds and opens the box; a redrawing keeps the choice
  boxOf('src/A.cs').querySelector('.lc-fold').click();
  const foldedA = bodyOf('src/A.cs').hidden;
  server.state = { ...server.state, comments: [...server.state.comments, comment({ line: 1, text: 'Other.' })] };
  for (const f of intervals) f();
  await wait();
  const reworkButton = action(root, 'lc-rework');
  const section = { title: root.querySelector('h4'), commentsUnder: all(boxOf('src/A.cs'), '[data-part="lc-comment"]').length, plus: all(root, '[data-action="lc-add"]').length };
  const toggle = action(root, 'lc-files-toggle');
  toggle.click();
  const navOpen = q(root, 'lc-files').className.includes('open');

  const readOnly = m.changedLines('demo', { id: 7, workItemId: '5' }, { layout: 'change', data, canComment: false });
  document.body.append(readOnly);
  await wait();
  console.log(JSON.stringify({
    foldedBefore, groups, linkText, headNew: headText('src/B.cs'), marksNew: marks('src/B.cs'), marksDeleted: marks('src/Old.cs'), marksRenamed: marks('lib/Moved.cs'),
    marksTest: marks('tests/ATests.cs'), marksPlain: marks('src/A.cs'), renamedHead: headText('lib/Moved.cs'), rowsA: rowsOf('src/A.cs'),
    afterGoto, foldedA, afterRedrawFoldedA: bodyOf('src/A.cs').hidden, afterRedrawTestHidden: bodyOf('tests/ATests.cs').hidden, barText: q(root, 'lc-bar').textContent, reworkLabel: reworkButton.textContent, reworkDisabled: reworkButton.disabled,
    pendingBefore, title: section.title, commentsUnder: section.commentsUnder, plus: section.plus, navOpen,
    readOnlyPlus: all(readOnly, '[data-action="lc-add"]').length, readOnlyComments: all(readOnly, '[data-part="lc-comment"]').length,
    readOnlyNote: q(readOnly, 'lc-scope-note')?.textContent, readOnlyRows: all(readOnly, '.lc-line').length,
  }));
}

if (scenario === 'scopes') {
  const p = await import(pathToFileURL(join(jsDir, 'pipeline.js')).href);
  const block = p.rawDiff('demo', { id: 7, workItemId: '5' });
  document.body.append(block);
  await wait();
  const snap = () => ({
    files: all(block, '.lc-box').map(b => b.getAttribute('data-file')), raw: all(block, '[data-part="raw-diff"]').length, text: block.textContent.includes('RAW GIT TEXT'),
    pressed: all(block, '.bt-seg-item').filter(b => b.getAttribute('aria-pressed') === 'true').map(b => b.getAttribute('data-scope')),
    plus: all(block, '[data-action="lc-add"]').length, sections: all(block, '[data-part="changed-lines"]').length,
  });
  const whole = snap();
  all(block, '.bt-seg-item').find(b => b.getAttribute('data-scope') === 'implement').click();
  await wait();
  console.log(JSON.stringify({ whole, implement: snap(), asked: server.calls.filter(c => c.path.includes('/runs/7/diff')).map(c => c.path) }));
}

// The one change drawn from files of one added line each, with what a scenario adds to them.
const oneLine = (path, over = {}) => ({ path, oldPath: path, added: 1, removed: 0, hunks: [{ header: '@@ -1,1 +1,2 @@', lines: [{ kind: 'add', oldNumber: null, newNumber: 2, text: 'x' }] }], ...over });
const mountChange = async files => {
  const root = m.changedLines('demo', { id: 7, workItemId: '5' }, { layout: 'change', data: { files }, canComment: true });
  document.body.append(root);
  await wait();
  return root;
};
const tick = async () => { for (const f of intervals) f(); await wait(); };
const lostOf = root => all(q(root, 'lc-lost') || new FakeElement('div'), '[data-part="lc-comment"]');

if (scenario === 'same-path-twice') {
  const root = await mountChange([oneLine('src/A.cs'), oneLine('src/A.cs'), oneLine('tests/ATests.cs')]);
  const hidden = () => all(root, '.lc-file-body').map(b => b.hidden);
  const heads = () => all(root, '.lc-fold');
  heads()[0].click();
  const firstFolded = hidden();
  heads()[1].click();
  heads()[0].click();
  const secondFolded = hidden();
  const links = all(root, '.lc-file-link');
  links[1].click();
  const focusSecond = document.activeElement === heads()[1];
  const afterGoto = hidden();
  links[0].click();
  console.log(JSON.stringify({ firstFolded, secondFolded, afterGoto, focusSecond, focusFirst: document.activeElement === heads()[0], links: links.length }));
}

if (scenario === 'file-notes') {
  const bare = (path, over) => oneLine(path, { added: 0, hunks: [], ...over });
  const root = await mountChange([
    bare('a.png', { isBinary: true }), bare('b.png', { isBinary: true, isNew: true }), bare('c.png', { isBinary: true, isDeleted: true }), bare('run.sh', { oldMode: '100644', newMode: '100755' }),
    bare('to.cs', { oldPath: 'from.cs' }), bare('empty.txt', { isNew: true }), bare('gone.txt', { isDeleted: true }),
    oneLine('both.sh', { oldMode: '100644', newMode: '100755' }), oneLine('was-empty.txt', { hunks: [{ header: '@@ -0,0 +1 @@', lines: [{ kind: 'add', oldNumber: null, newNumber: 1, text: 'x' }] }] }),
  ]);
  console.log(JSON.stringify(all(root, '.lc-box').map(b => [b.getAttribute('data-file'), all(b, '.lc-mark-chip').map(c => c.textContent).join(), q(b, 'lc-file-note')?.textContent ?? null])));
}

if (scenario === 'lost-comments') {
  server.state = { ...server.state, mirror: { enabled: true, pullRequestId: 22 }, comments: [comment(), comment({ file: 'src/Cut.cs', line: 9, text: 'In a file that was cut.', mirrorStatus: 'failed', mirrorError: '401' }),
    comment({ side: 'old', line: 77, text: '<b>Not in the diff.</b>' }), comment({ file: 'tests/ATests.cs', text: 'In a folded file.' })] };
  const root = await mountChange([oneLine('src/A.cs'), oneLine('tests/ATests.cs')]);
  // Focus after an edit goes back to the edit button, also when "Send again" stands before it; the same after Cancel.
  const editFailed = async close => {
    action(lostOf(root)[0], 'lc-edit').click();
    await wait();
    close(q(root, 'lc-editor'));
    await wait();
    return !!action(lostOf(root)[0], 'lc-resend') && document.activeElement === action(lostOf(root)[0], 'lc-edit');
  };
  const focusFailedSave = await editFailed(e => action(e, 'lc-save').click());
  const focusFailedCancel = await editFailed(e => action(e, 'lc-cancel').click());
  const before = { focusFailedSave, focusFailedCancel, bar: q(root, 'lc-bar').textContent, drawn: all(root, '[data-part="lc-comment"]').length, lost: lostOf(root).map(c => c.textContent), title: q(root, 'lc-lost').querySelector('h4').textContent,
    onHeads: all(root, '[data-part="lc-has"]').map(c => c.textContent), markup: all(root, 'b').filter(b => b.textContent.includes('Not in')).length };
  action(lostOf(root)[0], 'lc-resend').click();
  await wait();
  const resent = lostOf(root)[0].getAttribute('data-status');
  action(lostOf(root)[1], 'lc-edit').click();
  await wait();
  typeInto(q(root, 'lc-editor').querySelector('textarea'), 'Changed.');
  action(root, 'lc-save').click();
  await wait();
  const edited = lostOf(root)[1].textContent;
  const focusAfterEdit = document.activeElement === action(lostOf(root)[1], 'lc-edit');
  action(lostOf(root)[1], 'lc-delete').click();
  await wait();
  action(lostOf(root)[0], 'lc-delete').click();
  await wait();
  // Sent in an earlier rework and the line is gone: not listed. On a drawn line it still shows, read-only.
  server.state = { ...server.state, comments: [...server.state.comments, comment({ line: 300, reworkJobId: 'j1' }), comment({ reworkJobId: 'j1', text: 'Sent before.' })] };
  await tick();
  const sentBefore = [!!q(root, 'lc-lost'), all(root, '[data-status="run"]').length];
  server.state = { ...server.state, comments: server.state.comments.filter(c => !c.reworkJobId) };
  await tick();
  console.log(JSON.stringify({ ...before, sentBefore, resent, edited, focusAfterEdit, lostAfter: !!q(root, 'lc-lost'), barAfter: q(root, 'lc-bar').textContent, left: all(root, '[data-part="lc-comment"]').length }));
}

if (scenario === 'change-notes') {
  const root = await mountChange([oneLine('src/A.cs')]);
  const local = { bar: q(root, 'lc-bar').textContent, note: q(root, 'lc-local-note')?.textContent, empty: q(root, 'lc-empty')?.textContent, primaries: all(root, '.p').length };
  server.state = { ...server.state, mirror: { enabled: true, pullRequestId: 22 }, comments: [comment()] };
  await tick();
  console.log(JSON.stringify({ local, mirrored: { bar: q(root, 'lc-bar').textContent, note: !!q(root, 'lc-local-note'), empty: !!q(root, 'lc-empty'), primaries: all(root, '.p').length } }));
}

if (scenario === 'change-focus') {
  const root = await mountChange([oneLine('src/A.cs'), oneLine('src/A.cs')]);
  let line = 2;
  const kept = async find => {
    const old = find();
    old.focus();
    server.state = { ...server.state, comments: [...server.state.comments, comment({ line: line++ })] };
    await tick();
    return find() !== old && document.activeElement === find();
  };
  const r = { link: await kept(() => all(root, '.lc-file-link')[1]), head: await kept(() => all(root, '.lc-fold')[1]), edit: await kept(() => action(root, 'lc-edit')),
    rework: await kept(() => action(root, 'lc-rework')), toggle: await kept(() => action(root, 'lc-files-toggle')) };
  const outside = new FakeElement('button');
  document.body.append(outside);
  outside.focus();
  server.state = { ...server.state, comments: [] };
  await tick();
  r.outsideKept = document.activeElement === outside;
  // On a phone the list closes after a tap on a file, and the next tap on "Files" opens it again.
  const nav = () => [q(root, 'lc-files').className.includes('open'), action(root, 'lc-files-toggle').getAttribute('aria-expanded')].join();
  action(root, 'lc-files-toggle').click();
  const opened = nav();
  all(root, '.lc-file-link')[0].click();
  const picked = nav();
  action(root, 'lc-files-toggle').click();
  // A redraw while the confirm dialog is open: Cancel puts the focus on the button that is there now.
  server.state = { ...server.state, comments: [comment()] };
  await tick();
  action(root, 'lc-rework').click();
  server.state = { ...server.state, comments: [...server.state.comments, comment({ line: 8 })] };
  await tick();
  askDialog.fire('cancel', {});
  await wait();
  console.log(JSON.stringify({ ...r, opened, picked, reopened: nav(), afterCancel: document.activeElement === action(root, 'lc-rework') }));
}

if (scenario === 'scope-fails') {
  const p = await import(pathToFileURL(join(jsDir, 'pipeline.js')).href);
  const real = globalThis.fetch;
  const refuse = (status, error) => ({ ok: false, status, headers: { get: () => null }, text: async () => JSON.stringify({ error }) });
  let linesFail = false; let answer = null;
  globalThis.fetch = async (url, options) => {
    if (/\/diff($|\?)/.test(String(url))) return answer ? { ...refuse(200), ok: true, text: async () => JSON.stringify(answer) } : refuse(404, 'Run 7 has no base commit to compare with.');
    return linesFail && String(url).endsWith('/diff-lines') ? refuse(409, 'The branch cannot be read.') : real(url, options);
  };
  server.state = { ...server.state, comments: [comment()] };
  const open = async () => { const block = p.rawDiff('demo', { id: 7, workItemId: '5' }); document.body.append(block); await wait(); return block; };
  const snap = b => ({ boxes: all(b, '.lc-box').length, comments: all(b, '[data-part="lc-comment"]').length, lost: lostOf(b).length, plus: all(b, '[data-action="lc-add"]').length,
    retry: !!action(b, 'lc-retry'), raw: q(b, 'raw-diff')?.textContent ?? null, note: q(b, 'raw-diff-note')?.textContent, banner: b.querySelector('.banner.bad')?.textContent ?? null, noChange: !!q(b, 'lc-no-change') });
  const noBase = snap(await open());
  linesFail = true;
  const block = await open();
  const bothFail = snap(block);
  linesFail = false;
  action(block, 'lc-retry').click();
  await wait();
  const afterRetry = snap(block);
  const reply = (over = {}) => ({ scope: 'whole', scopes: [{ id: 'whole', label: 'Whole branch' }], diff: 'RAW GIT TEXT', truncated: false, files: [], omittedFiles: 0, ...over });
  const step = { scope: 'implement', scopes: [{ id: 'whole', label: 'Whole branch' }, { id: 'implement', label: 'Implement/Fix' }], truncated: true };
  answer = reply({ ...step, files: diff.files, omittedFiles: 2 });
  const cut = snap(await open());
  answer = reply({ ...step, omittedFiles: 3 });
  const nothingFits = snap(await open());
  // The whole branch above the limit: the scoped answer has one file, or none, but every file of diff-lines takes comments.
  const plusFiles = b => all(b, '.lc-box').filter(x => action(x, 'lc-add')).map(x => x.getAttribute('data-file'));
  const small = diff.files;
  diff.files = [...small, oneLine('src/AfterTheCut.cs')];
  answer = reply({ truncated: true, files: small, omittedFiles: 1 });
  let big = await open();
  const wholeCut = { ...snap(big), plusFiles: plusFiles(big) };
  answer = reply({ truncated: true, omittedFiles: 2 });
  big = await open();
  const wholeNothingFits = { ...snap(big), plusFiles: plusFiles(big) };
  linesFail = true;
  const wholeCutFails = snap(await open());
  answer = reply({ diff: '' });
  linesFail = true;
  const branchGone = snap(await open());
  console.log(JSON.stringify({ noBase, bothFail, afterRetry, cut, nothingFits, wholeCut, wholeNothingFits, wholeCutFails, branchGone }));
}

if (scenario === 'unchanged-lines') {
  const ln = (kind, o, n, text) => ({ kind, oldNumber: o, newNumber: n, text });
  const two = { path: 'src/X.cs', oldPath: 'src/X.cs', added: 2, removed: 1, newLineCount: 60, hunks: [
    { header: '@@ -10,3 +10,3 @@', lines: [ln('ctx', 10, 10, 'a'), ln('del', 11, null, 'b'), ln('add', null, 11, 'B'), ln('ctx', 12, 12, 'c')] },
    { header: '@@ -48,2 +50,3 @@', lines: [ln('ctx', 48, 50, 'd'), ln('add', null, 51, 'e'), ln('add', null, 52, 'f')] },
  ] };
  const root = await mountChange([two, oneLine('src/New.cs', { isNew: true })]);
  const buttons = () => all(root, '[data-action="lc-more"]');
  const before = buttons().map(b => b.textContent);
  buttons()[1].click();
  await wait();
  const between = all(root, '.lc-row').filter(r => r.querySelector('.lc-code').textContent.startsWith('text ')).map(r => [...all(r, '.lc-no').map(t => t.textContent), r.querySelector('.lc-code').textContent]);
  const afterLoad = buttons().map(b => b.textContent);
  const asked = server.calls.filter(c => c.path.includes('/diff-context')).map(c => c.path.split('?')[1]);
  // The last hunk adds a line, so the old numbers after it are one less than the new ones plus the earlier offset.
  buttons()[1].click();
  await wait();
  const tail = all(root, '.lc-row').filter(r => r.querySelector('.lc-code').textContent === 'text 53').map(r => all(r, '.lc-no').map(t => t.textContent));
  console.log(JSON.stringify({ before, between: [between[0], between.at(-1), between.length], afterLoad, asked, tail }));
}

// A file that is folded away or filtered out stays in the page with `hidden`: what a person sees are the others.
const isSeen = (root, el) => { for (let n = el; n && n !== root; n = n.parentNode) if (n.hidden) return false; return true; };
const seenLinks = root => all(root, '[data-action="lc-big-file"]').filter(b => isSeen(root, b));
const bigEntry = (path, over = {}) => ({ path, oldPath: path, added: 1, removed: 0, hunks: [], folded: true, ...over });
const mountBig = async (files, options = {}) => {
  const root = m.changedLines('demo', { id: 7, workItemId: '5' }, { layout: 'change', data: { files, large: true, ...options.data }, canComment: true, scope: 'whole', reload: options.reload });
  document.body.append(root);
  await wait();
  return root;
};
const folderButton = (root, dir) => all(root, '[data-action="lc-big-folder"]').find(b => b.getAttribute('data-dir') === dir);
const fileButton = (root, path) => all(root, '[data-action="lc-big-file"]').find(b => b.getAttribute('data-file') === path);
const plusIn = (root, path, line) => all(root, '[data-action="lc-add"]').find(b => b.getAttribute('data-key') === m.lineKey(path, 'new', line));
const textOf = root => all(root, '.lc-text').map(a => [a.value, isSeen(root, a)]);
// Opens a file of a very big change and types a comment on its line 2 without saving it.
const typeUnsaved = async (root, dir, path) => {
  folderButton(root, dir).click();
  fileButton(root, path).click();
  await wait();
  plusIn(root, path, 2).click();
  typeInto(root.querySelector('.lc-text'), 'Not saved yet.');
  await wait();
};

if (scenario === 'unsaved-reopened-file') {
  const root = await mountBig([bigEntry('src/A.cs'), bigEntry('src/B.cs')]);
  await typeUnsaved(root, 'src', 'src/A.cs');
  fileButton(root, 'src/A.cs').click();
  const closed = textOf(root);
  fileButton(root, 'src/A.cs').click();
  await wait();
  console.log(JSON.stringify({ closed, reopened: textOf(root), reads: server.calls.filter(c => c.path.includes('/diff-file')).length }));
}

if (scenario === 'unsaved-folded-away') {
  const root = await mountBig([bigEntry('src/A.cs'), bigEntry('lib/B.cs')]);
  await typeUnsaved(root, 'src', 'src/A.cs');
  folderButton(root, 'src').click();
  const folded = textOf(root);
  // Another "+" finds the unsaved text, opens its folder and gives it the focus; no second editor replaces it.
  folderButton(root, 'lib').click();
  fileButton(root, 'lib/B.cs').click();
  await wait();
  plusIn(root, 'lib/B.cs', 2).click();
  const afterFolder = { texts: textOf(root), focus: document.activeElement === root.querySelector('.lc-text') };
  typeInto(q(root, 'lc-find'), 'b.cs');
  const filtered = textOf(root);
  plusIn(root, 'lib/B.cs', 2).click();
  console.log(JSON.stringify({ folded, afterFolder, filtered, afterFilter: { texts: textOf(root), focus: document.activeElement === root.querySelector('.lc-text'), query: q(root, 'lc-find').value } }));
}

if (scenario === 'unsaved-in-a-gap') {
  const ctx = (o, n) => ({ kind: 'ctx', oldNumber: o, newNumber: n, text: 'c' });
  const root = await mountChange([{ path: 'src/X.cs', oldPath: 'src/X.cs', added: 0, removed: 0, hunks: [
    { header: '@@ -1,1 +1,1 @@', lines: [ctx(1, 1)] }, { header: '@@ -900,1 +900,1 @@', lines: [ctx(900, 900)] }] }]);
  action(root, 'lc-more').click();
  await wait();
  plusIn(root, 'src/X.cs', 10).click();
  typeInto(root.querySelector('.lc-text'), 'Not saved yet.');
  const left = action(root, 'lc-more').textContent;
  action(root, 'lc-more').click();
  await wait();
  const numbers = all(root, '.lc-row').map(r => Number(all(r, '.lc-no')[1].textContent));
  console.log(JSON.stringify({ left, texts: textOf(root), rows: numbers.length, inOrder: numbers.every((n, i) => n === i + 1), more: !!action(root, 'lc-more') }));
}

if (scenario === 'big-comments') {
  server.state = { ...server.state, comments: [comment({ text: 'On a changed line.' }), comment({ line: 500, text: 'Line is gone.' }), comment({ file: 'src/B.cs', reworkJobId: 'j1', text: 'Sent before.' })] };
  const root = await mountBig([bigEntry('src/A.cs'), bigEntry('src/B.cs'), bigEntry('lib/C.cs')]);
  const mark = el => el.querySelector('.lc-has').textContent;
  const snap = () => ({ lost: lostOf(root).map(c => c.querySelector('.lc-body')?.textContent ?? 'editor'), src: mark(folderButton(root, 'src')), lib: mark(folderButton(root, 'lib')), a: mark(fileButton(root, 'src/A.cs')), b: mark(fileButton(root, 'src/B.cs')),
    drawn: all(root, '[data-part="lc-comment"]').length, texts: textOf(root).map(t => t[0]) });
  const before = snap();
  // The comment is being edited in the list when its file is opened: the same editor moves under the line.
  action(lostOf(root)[0], 'lc-edit').click();
  typeInto(root.querySelector('.lc-text'), 'Edited, not saved.');
  folderButton(root, 'src').click();
  fileButton(root, 'src/A.cs').click();
  await wait();
  const loaded = { ...snap(), under: !!fileButton(root, 'src/A.cs').parentNode.querySelector('.lc-text') };
  action(root, 'lc-cancel').click();
  fileButton(root, 'src/A.cs').click();
  await tick();
  server.state = { ...server.state, comments: [...server.state.comments, comment({ file: 'lib/C.cs', text: 'New.' })] };
  await tick();
  console.log(JSON.stringify({ before, loaded, closedAndRedrawn: snap() }));
}

if (scenario === 'gap-comments') {
  const ln = n => ({ kind: 'ctx', oldNumber: n, newNumber: n, text: 'c' });
  server.state = { ...server.state, comments: [comment({ file: 'src/X.cs', line: 5, text: 'On an unchanged line.' })] };
  const root = await mountChange([{ path: 'src/X.cs', oldPath: 'src/X.cs', added: 0, removed: 0, hunks: [{ header: '@@ -10,1 +10,1 @@', lines: [ln(10)] }] }]);
  const snap = () => ({ lost: lostOf(root).length, head: q(root, 'lc-has').textContent, drawn: all(root, '[data-part="lc-comment"]').length });
  const before = snap();
  action(root, 'lc-more').click();
  await wait();
  console.log(JSON.stringify({ before, after: snap(), title: !!q(root, 'lc-lost') }));
}

if (scenario === 'branch-moved') {
  const p = await import(pathToFileURL(join(jsDir, 'pipeline.js')).href);
  const real = globalThis.fetch;
  const answer = (status, data) => ({ ok: status < 300, status, headers: { get: () => null }, text: async () => JSON.stringify(data) });
  const two = { ...oneLine('src/A.cs'), hunks: [{ header: '@@ -10,1 +10,2 @@', lines: [{ kind: 'add', oldNumber: null, newNumber: 11, text: 'x' }] }] };
  let head = 'aaa'; let large = false; let noBase = false;
  globalThis.fetch = async (url, options) => {
    const u = new URL(String(url), 'http://x');
    if (u.pathname.endsWith('/diff') && noBase) return answer(404, { error: 'Run 7 has no base commit to compare with.' });
    if (u.pathname.endsWith('/diff-lines')) return answer(200, { files: [two] });
    if (u.pathname.endsWith('/diff')) return answer(200, { scope: 'whole', scopes: [{ id: 'whole', label: 'Whole branch' }], diff: '', truncated: false, files: large ? [bigEntry('src/A.cs')] : [two], large, head });
    if (/\/diff-(file|context)$/.test(u.pathname) && u.searchParams.get('head') !== head) { server.calls.push({ path: u.pathname + u.search }); return answer(409, { error: 'The branch of this run has changed.' }); }
    return real(url, options);
  };
  const open = async () => { const block = p.rawDiff('demo', { id: 7, workItemId: '5' }); document.body.append(block); await wait(); return block; };
  const block = await open();
  plusIn(block, 'src/A.cs', 11).click();
  typeInto(block.querySelector('.lc-text'), 'Not saved yet.');
  head = 'bbb';
  action(block, 'lc-more').click();
  await wait();
  const gap = { text: q(block, 'lc-moved').textContent, sent: new URL(server.calls.at(-1).path, 'http://x').searchParams.get('head') };
  action(block, 'lc-reload').click();
  await wait();
  const kept = { texts: textOf(block).map(t => t[0]), toast: toasts.textContent, still: !!q(block, 'lc-moved') };
  action(block, 'lc-cancel').click();
  action(block, 'lc-more').click();
  await wait();
  action(block, 'lc-reload').click();
  await wait();
  action(block, 'lc-more').click();
  await wait();
  const reloaded = { moved: !!q(block, 'lc-moved'), rows: all(block, '.lc-row').length };
  large = true;
  const bigBlock = await open();
  head = 'ccc';
  folderButton(bigBlock, 'src').click();
  fileButton(bigBlock, 'src/A.cs').click();
  await wait();
  const file = q(bigBlock, 'lc-moved').textContent;
  action(bigBlock, 'lc-reload').click();
  await wait();
  folderButton(bigBlock, 'src').click();
  fileButton(bigBlock, 'src/A.cs').click();
  await wait();
  const fileAfter = all(bigBlock, '.lc-code').map(c => c.textContent);
  noBase = true;
  const fallback = await open();
  console.log(JSON.stringify({ gap, kept, reloaded, file, fileAfter, fallback: { boxes: all(fallback, '.lc-box').length, more: !!action(fallback, 'lc-more') } }));
}

if (scenario === 'scope-unsaved') {
  const p = await import(pathToFileURL(join(jsDir, 'pipeline.js')).href);
  const block = p.rawDiff('demo', { id: 7, workItemId: '5' });
  document.body.append(block);
  await wait();
  const scopeButton = () => all(block, '.bt-seg-item').find(b => b.getAttribute('data-scope') === 'implement');
  const snap = () => ({ texts: textOf(block).map(t => t[0]), focus: document.activeElement === block.querySelector('.lc-text'),
    pressed: all(block, '.bt-seg-item').filter(b => b.getAttribute('aria-pressed') === 'true').map(b => b.getAttribute('data-scope')),
    asked: server.calls.filter(c => c.path.includes('scope=implement')).length });
  plusOf(block, 'new', 2).click();
  typeInto(block.querySelector('.lc-text'), 'Not saved yet.');
  scopeButton().click();
  await wait();
  const kept = snap();
  typeInto(block.querySelector('.lc-text'), '   ');
  scopeButton().click();
  await wait();
  console.log(JSON.stringify({ kept, switched: snap() }));
}

if (scenario === 'scope-typed-while-loading') {
  const p = await import(pathToFileURL(join(jsDir, 'pipeline.js')).href);
  const real = globalThis.fetch;
  let arrive = null; let fail = false;
  globalThis.fetch = async (url, options) => {
    if (!String(url).includes('scope=implement')) return real(url, options);
    await new Promise(r => { arrive = r; });
    return fail ? { ok: false, status: 500, headers: { get: () => null }, text: async () => JSON.stringify({ error: 'No answer.' }) } : real(url, options);
  };
  const run = async failing => {
    fail = failing;
    toasts.replaceChildren();
    const block = p.rawDiff('demo', { id: 7, workItemId: '5' });
    document.body.append(block);
    await wait();
    all(block, '.bt-seg-item').find(b => b.getAttribute('data-scope') === 'implement').click();
    await wait();
    plusOf(block, 'new', 2).click();
    typeInto(block.querySelector('.lc-text'), 'Typed while loading.');
    arrive();
    await wait();
    return { texts: textOf(block), focus: document.activeElement === block.querySelector('.lc-text'), toast: toasts.textContent,
      pressed: all(block, '.bt-seg-item').filter(b => b.getAttribute('aria-pressed') === 'true').map(b => b.getAttribute('data-scope')) };
  };
  console.log(JSON.stringify([await run(false), await run(true)]));
}

if (scenario === 'scope-refused-toast') {
  const p = await import(pathToFileURL(join(jsDir, 'pipeline.js')).href);
  const block = p.rawDiff('demo', { id: 7, workItemId: '5' });
  document.body.append(block);
  await wait();
  plusOf(block, 'new', 2).click();
  typeInto(block.querySelector('.lc-text'), 'Not saved yet.');
  all(block, '.bt-seg-item').find(b => b.getAttribute('data-scope') === 'implement').click();
  console.log(JSON.stringify({ toast: toasts.textContent }));
}

if (scenario === 'first-file-over-the-limit') {
  const p = await import(pathToFileURL(join(jsDir, 'pipeline.js')).href);
  const real = globalThis.fetch;
  const answer = data => ({ ok: true, status: 200, headers: { get: () => null }, text: async () => JSON.stringify(data) });
  const two = { ...oneLine('src/A.cs'), hunks: [{ header: '@@ -10,1 +10,2 @@', lines: [{ kind: 'add', oldNumber: null, newNumber: 11, text: 'x' }] }] };
  globalThis.fetch = async (url, options) => {
    const u = new URL(String(url), 'http://x');
    if (u.pathname.endsWith('/diff-lines')) return answer({ files: [two], head: 'aaa' });
    if (u.pathname.endsWith('/diff')) return answer({ scope: 'whole', scopes: [], diff: 'cut', truncated: true, omittedFiles: 1, files: [], head: 'aaa' });
    return real(url, options);
  };
  const block = p.rawDiff('demo', { id: 7, workItemId: '5' });
  document.body.append(block);
  await wait();
  console.log(JSON.stringify({ more: action(block, 'lc-more')?.textContent ?? null }));
}

if (scenario === 'closed-folder-editor') {
  const gone = text => comment({ file: 'src/Gone.cs', text });
  server.state = { ...server.state, comments: [comment({ text: 'On a changed line.' }), gone('one'), gone('two')] };
  const open = async () => {
    const root = await mountBig([bigEntry('src/A.cs')]);
    action(lostOf(root)[0], 'lc-edit').click();
    typeInto(root.querySelector('.lc-text'), 'Edited, not saved.');
    folderButton(root, 'src').click();
    fileButton(root, 'src/A.cs').click();
    return root;
  };
  let root = await open();
  folderButton(root, 'src').click(); // the folder is closed before the lines arrive, the file is not
  await wait();
  const closed = { texts: textOf(root), expanded: folderButton(root, 'src').getAttribute('aria-expanded') };
  // The lines arrive for a drawing that was replaced (a comment was deleted), so the next drawing is what moves the editor.
  root = await open();
  fileButton(root, 'src/A.cs').click();
  folderButton(root, 'src').click();
  const deleteLost = async () => { action(lostOf(root)[0], 'lc-delete').click(); await wait(); };
  await deleteLost();
  await deleteLost();
  console.log(JSON.stringify({ closed, redrawn: textOf(root) }));
}

if (scenario === 'editor-arrives-with-typed-find') {
  server.state = { ...server.state, comments: [comment({ text: 'On a changed line.' })] };
  const root = await mountBig([bigEntry('src/A.cs'), bigEntry('lib/B.cs')]);
  action(lostOf(root)[0], 'lc-edit').click();
  typeInto(root.querySelector('.lc-text'), 'Edited, not saved.');
  folderButton(root, 'src').click();
  fileButton(root, 'src/A.cs').click();
  typeInto(q(root, 'lc-find'), 'b.cs'); // typed after the file was opened, before its lines arrive
  await wait();
  console.log(JSON.stringify({ query: q(root, 'lc-find').value, expanded: fileButton(root, 'src/A.cs').getAttribute('aria-expanded'), texts: all(root, '.lc-text').map(a => a.value) }));
}

if (scenario === 'folded-file-with-editor') {
  const gone = text => comment({ file: 'src/Gone.cs', text });
  server.state = { ...server.state, comments: [comment({ text: 'On a changed line.' }), gone('one')] };
  const root = await mountBig([bigEntry('src/A.cs')]);
  action(lostOf(root)[0], 'lc-edit').click();
  typeInto(root.querySelector('.lc-text'), 'Edited, not saved.');
  folderButton(root, 'src').click();
  fileButton(root, 'src/A.cs').click();
  await wait(); // the editor is under its line now
  const before = textOf(root);
  typeInto(q(root, 'lc-find'), 'a.cs');
  fileButton(root, 'src/A.cs').click(); // folded on purpose
  action(lostOf(root)[0], 'lc-delete').click();
  await wait();
  console.log(JSON.stringify({ before, texts: textOf(root), expanded: fileButton(root, 'src/A.cs').getAttribute('aria-expanded'), query: q(root, 'lc-find').value }));
}

if (scenario === 'folded-gap-editor') {
  const ln = n => ({ kind: 'ctx', oldNumber: n, newNumber: n, text: 'c' });
  const file = path => ({ path, oldPath: path, added: 0, removed: 0, hunks: [{ header: '@@ -10,1 +10,1 @@', lines: [ln(10)] }] });
  server.state = { ...server.state, comments: [comment({ file: 'src/X.cs', line: 5, text: 'On an unchanged line.' })] };
  const root = await mountChange([file('src/X.cs'), file('src/Y.cs')]);
  const fold = () => all(root, '.lc-fold')[0];
  action(lostOf(root)[0], 'lc-edit').click();
  typeInto(root.querySelector('.lc-text'), 'Edited, not saved.');
  action(root, 'lc-more').click();
  fold().click(); // folded before the lines arrive
  await wait();
  const moved = { texts: textOf(root), expanded: fold().getAttribute('aria-expanded') };
  // Folded on purpose now: lines of another file do not open it again.
  fold().click();
  action(root, 'lc-more').click();
  await wait();
  console.log(JSON.stringify({ moved, foldedLater: textOf(root), rows: all(root, '.lc-row').length }));
}

if (scenario === 'no-local-branch') {
  const p = await import(pathToFileURL(join(jsDir, 'pipeline.js')).href);
  const real = globalThis.fetch;
  const answer = data => ({ ok: true, status: 200, headers: { get: () => null }, text: async () => JSON.stringify(data) });
  const two = { ...oneLine('src/A.cs'), hunks: [{ header: '@@ -10,1 +10,2 @@', lines: [{ kind: 'add', oldNumber: null, newNumber: 11, text: 'x' }] }] };
  globalThis.fetch = async (url, options) => {
    const u = new URL(String(url), 'http://x');
    if (u.pathname.endsWith('/diff-lines')) return answer({ files: [two] });
    if (u.pathname.endsWith('/diff')) return answer({ scope: 'whole', scopes: [], diff: '', truncated: false, files: [] });
    return real(url, options);
  };
  const block = p.rawDiff('demo', { id: 7, workItemId: '5' });
  document.body.append(block);
  await wait();
  console.log(JSON.stringify({ boxes: all(block, '.lc-box').length, more: !!action(block, 'lc-more'), plus: all(block, '[data-action="lc-add"]').length }));
}

if (scenario === 'closed-file-editor') {
  server.state = { ...server.state, comments: [comment({ text: 'On a changed line.' })] };
  const root = await mountBig([bigEntry('src/A.cs')]);
  action(lostOf(root)[0], 'lc-edit').click();
  typeInto(root.querySelector('.lc-text'), 'Edited, not saved.');
  folderButton(root, 'src').click();
  fileButton(root, 'src/A.cs').click();
  fileButton(root, 'src/A.cs').click(); // closed before its lines arrive
  await wait();
  console.log(JSON.stringify({ texts: textOf(root), expanded: fileButton(root, 'src/A.cs').getAttribute('aria-expanded') }));
}

if (scenario === 'big-find-and-rename') {
  const root = await mountBig([bigEntry('src/New.cs', { oldPath: 'src/Old.cs' })]);
  const find = q(root, 'lc-find');
  find.focus();
  typeInto(find, 'new');
  document.activeElement = null; // a browser takes the focus from an element that a drawing moves
  find.focus();
  server.state = { ...server.state, comments: [comment()] };
  await tick();
  // No text node "null" may come from an empty part of a file's box.
  seenLinks(root)[0].click();
  await wait();
  console.log(JSON.stringify({ focus: document.activeElement === q(root, 'lc-find'), value: q(root, 'lc-find').value, rename: seenLinks(root)[0].querySelector('.lc-path').textContent,
    body: root.querySelector('.lc-big-body').textContent }));
}

if (scenario === 'big-change') {
  const folded = (path, over = {}) => ({ path, oldPath: path, added: 2, removed: 1, hunks: [], folded: true, ...over });
  const api = Array.from({ length: 24 }, (_, i) => folded(`src/Api/Controllers/C${String(i).padStart(2, '0')}.cs`));
  const files = [folded('README.md'), folded('docs/guide.md'), ...api, folded('src/Api/logo.png', { isBinary: true }), folded('src/Api/Big.cs', { tooBig: true, added: 3000 })];
  const root = m.changedLines('demo', { id: 7, workItemId: '5' }, { layout: 'change', data: { files, large: true }, canComment: true, scope: 'whole' });
  document.body.append(root);
  await wait();
  const dirs = () => all(root, '[data-action="lc-big-folder"]').map(b => [b.getAttribute('data-dir'), b.querySelector('.lc-big-dir').textContent, b.querySelector('.lc-big-count').textContent, b.querySelector('.lc-counts').textContent]);
  const links = () => seenLinks(root);
  const folders = dirs();
  const note = q(root, 'lc-big-note').textContent;
  const fileCalls = () => server.calls.filter(c => c.path.includes('/diff-file')).map(c => c.path.split('?')[1]);
  const asked0 = fileCalls().length;
  all(root, '[data-action="lc-big-folder"]').find(b => b.getAttribute('data-dir') === 'src/Api').click();
  const shown = links().length;
  const moreButton = action(root, 'lc-big-more').textContent;
  action(root, 'lc-big-more').click();
  const shownAll = links().length;
  const find = q(root, 'lc-find');
  typeInto(find, 'c07');
  const filtered = links().map(b => b.getAttribute('data-file'));
  links()[0].click();
  await wait();
  const loaded = { calls: fileCalls(), rows: all(root, '.lc-code').map(c => c.textContent) };
  const notes = [];
  for (const name of ['logo', 'big.cs']) {
    typeInto(find, name);
    links()[0].click();
    await wait();
    notes.push(...all(root, '[data-part="lc-file-note"]').map(n => n.textContent));
  }
  typeInto(find, 'nothing-like-this');
  const none = q(root, 'lc-big-none')?.textContent;
  console.log(JSON.stringify({ note, folders, asked0, shown, moreButton, shownAll, filtered, loaded, callsAfter: fileCalls().length, notes, none }));
}

if (scenario === 'folds-of-another-list') {
  const { changeView } = await import(pathToFileURL(join(jsDir, 'diffchange.js')).href);
  const view = changeView(() => new FakeElement('div'), new Set());
  const hidden = list => all(list, '.lc-box').map(b => [b.getAttribute('data-file'), b.querySelector('.lc-file-body').hidden].join());
  const first = view([oneLine('src/A.cs'), oneLine('src/B.cs'), oneLine('src/B.cs')]);
  all(first, '.lc-fold')[1].click();
  console.log(JSON.stringify({ first: hidden(first), second: hidden(view([oneLine('src/B.cs'), oneLine('src/C.cs'), oneLine('src/B.cs')])) }));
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
