// Runs the real project checklist module (wwwroot/js/projectchecklist.js) against a small fake DOM with injected reads.
// Usage: node checklist-harness.mjs <scenario> <js folder>. Prints one JSON object; ProjectChecklistPageTests asserts on it.
import { FakeElement, FakeNode, FakeText } from './fakedom.mjs';

globalThis.Node = FakeNode;
globalThis.CSS = { escape: s => s };
const toasts = new FakeElement('div');
globalThis.document = {
  body: new FakeElement('body'), createElement: t => new FakeElement(t), createTextNode: t => new FakeText(t), createElementNS: (ns, t) => new FakeElement(t),
  getElementById: id => (id === 'toasts' ? toasts : null), addEventListener() {}, removeEventListener() {}, hidden: false, activeElement: null,
};
globalThis.__api = { get: async () => ({}), post: async () => ({}) };

const [, , scenario, jsDir] = process.argv;
const { projectChecklist } = await import(`file://${jsDir.replace(/\\/g, '/')}/projectchecklist.js`);

const item = (id, title, state, extra = {}) => ({ id, title, state, detail: `${title} detail`, link: state === 'open' ? `#/p/demo/${id}` : null, ...extra });
const open = () => ({
  visible: true,
  items: [item('conventions', 'Conventions confirmed', 'open'), item('style-rule', 'Style rule accepted', 'open'), item('repo-assets', 'Repository assets reviewed', 'done'), item('doctor', 'Doctor passes', 'done')],
});
const allSkipped = () => ({ visible: false, items: open().items.map(i => (i.state === 'open' ? { ...i, state: 'skipped', link: null } : i)) });
const oneLeft = () => ({ visible: true, items: open().items.map(i => (i.id === 'conventions' ? { ...i, state: 'skipped', link: null } : i)) });

const parts = (el, name) => el.querySelectorAll(`[data-part="${name}"]`);
const describe = block => block && ({
  rows: block.querySelectorAll('.onb-item').map(r => ({ id: r.getAttribute('data-id'), state: r.getAttribute('data-state'), mark: r.querySelector('[data-part="checklist-mark"]').textContent, buttons: r.querySelectorAll('button').map(b => b.textContent), links: r.querySelectorAll('a').map(a => a.getAttribute('href')) })),
  text: block.textContent,
});

const calls = [];
const holder = new FakeElement('div');
let result = {};

if (scenario === 'open') {
  const block = await projectChecklist('demo', { read: async () => open() });
  result = { shown: !!block, ...describe(block) };
} else if (scenario === 'hidden') {
  result = { block: await projectChecklist('demo', { read: async () => ({ visible: false, items: open().items }) }) === null };
} else if (scenario === 'read-failed') {
  result = { block: await projectChecklist('demo', { read: async () => { throw new Error('boom'); } }) === null };
} else if (scenario === 'skip-one') {
  const block = await projectChecklist('demo', { read: async () => open(), skip: async id => { calls.push(['skip', id]); return oneLeft(); } });
  holder.append(block);
  parts(block.querySelectorAll('.onb-item')[0], 'checklist-skip')[0].click();
  await new Promise(r => setTimeout(r, 0));
  result = { calls, still: block.parentNode === holder, ...describe(block) };
} else if (scenario === 'skip-last') {
  const block = await projectChecklist('demo', { read: async () => open(), skip: async id => { calls.push(['skip', id]); return allSkipped(); } });
  holder.append(block);
  parts(block.querySelectorAll('.onb-item')[1], 'checklist-skip')[0].click();
  await new Promise(r => setTimeout(r, 0));
  result = { calls, attached: block.parentNode === holder };
} else if (scenario === 'restore') {
  const block = await projectChecklist('demo', { read: async () => oneLeft(), restore: async id => { calls.push(['restore', id]); return open(); } });
  holder.append(block);
  const back = parts(block, 'checklist-restore');
  const count = back.length;
  back[0].click();
  await new Promise(r => setTimeout(r, 0));
  result = { calls, restoreButtons: count, ...describe(block) };
} else if (scenario === 'skip-failed') {
  const block = await projectChecklist('demo', { read: async () => open(), skip: async () => { throw new Error('nope'); } });
  holder.append(block);
  parts(block, 'checklist-skip')[0].click();
  await new Promise(r => setTimeout(r, 0));
  result = { attached: block.parentNode === holder, ...describe(block), toast: toasts.textContent };
}

// ----- task 840: the detected values, "Use it" and the setup dialog -----
const tick = () => new Promise(r => setTimeout(r, 0));
const allOpen = () => ({ visible: true, items: open().items.map(i => (i.id === 'repo-assets' ? item('repo-assets', 'Repository assets reviewed', 'open') : i)) });
const none = reason => ({ template: null, evidence: null, reason });
const detection = () => ({
  conventions: { error: null, naming: { branch: none('no branches'), commit: { template: '{type}: {subject}', evidence: '41 of 50 commits look like feat(scope): …', reason: null }, pullRequestTitle: none('not read') } },
  repoAssets: { error: null, recommended: 'rules', assets: { warning: 'prompt injection', groups: [{ title: 'Rules and instructions', locked: false, files: [{ relativePath: 'AGENTS.md', sizeBytes: 4000 }] }] } },
});
const estimate = { agentRuns: 1, maxSteps: 30, maxTokens: 200000 };
const idle = async () => ({ state: 'not-started', message: '', estimate });
const card = async (options = {}) => {
  const block = await projectChecklist('demo', {
    read: async () => allOpen(), detect: async () => { calls.push(['detect']); return detection(); },
    setup: async body => { calls.push(['setup', body]); return { visible: true, items: allOpen().items.map(i => (i.id === 'conventions' ? item('conventions', 'Conventions confirmed', 'done') : i)) }; },
    analysis: idle, ...options,
  });
  document.body.append(block);
  await tick();
  return block;
};
const dialog = () => document.body.querySelector('[data-part="setup-dialog"]');
const part = (el, name) => el.querySelector(`[data-part="${name}"]`);
const openSetup = async block => { part(block, 'checklist-setup').click(); await tick(); return dialog(); };
const detected = block => block.querySelectorAll('[data-part="checklist-detected"]').map(e => e.textContent);

if (scenario === 'detected') {
  const block = await card();
  result = { calls, detected: detected(block), ...describe(block) };
} else if (scenario === 'use-it') {
  const block = await card();
  part(block, 'checklist-use').click();
  await tick();
  result = { calls, ...describe(block) };
} else if (scenario === 'detect-failed') {
  const block = await card({ detect: async () => { throw new Error('git broke'); } });
  result = { errors: block.querySelectorAll('[role="alert"]').map(e => e.textContent), ...describe(block) };
} else if (scenario === 'dialog-untick') {
  const block = await card();
  const d = await openSetup(block);
  const boxes = ['setup-conventions', 'setup-style-rule', 'setup-repo-assets'].map(n => part(d, n));
  const before = boxes.map(b => b.checked);
  const focused = document.activeElement === boxes[0];
  const text = d.textContent;
  boxes[1].checked = false; boxes[1].fire('change', {});
  part(d, 'setup-confirm').click();
  await tick();
  result = { calls, before, focused, dialogText: text, closed: dialog() === null };
} else if (scenario === 'dialog-nothing-ticked') {
  const block = await card();
  const d = await openSetup(block);
  for (const b of d.querySelectorAll('input').filter(i => i.getAttribute('type') === 'checkbox')) { b.checked = false; b.fire('change', {}); }
  result = { disabled: part(d, 'setup-confirm').disabled };
} else if (scenario === 'dialog-cancel') {
  const block = await card();
  let d = await openSetup(block);
  d.fire('cancel', {});
  const escClosed = dialog() === null;
  const focusBack = document.activeElement === part(block, 'checklist-setup');
  d = await openSetup(block);
  part(d, 'setup-cancel').click();
  result = { calls, escClosed, focusBack, cancelClosed: dialog() === null };
} else if (scenario === 'not-available') {
  const block = await card({ analysis: async () => ({ state: 'not-available', message: '', estimate }) });
  const d = await openSetup(block);
  result = { styleStep: part(d, 'setup-style-rule') !== null };
} else if (scenario === 'running') {
  const block = await card({ analysis: async () => ({ state: 'running', message: 'The analysis runs in the background.', estimate }), wait: () => new Promise(() => {}) });
  result = { disabled: part(block, 'checklist-setup').disabled, title: part(block, 'checklist-setup').getAttribute('title'), ...describe(block) };
} else if (scenario === 'proposal') {
  const waiting = { visible: true, items: allOpen().items.map(i => (i.id === 'style-rule' ? { ...i, detail: 'A Code style proposal waits for your review.', link: '#/p/demo/knowledge', proposalId: 7 } : i)) };
  const block = await card({ read: async () => waiting });
  const row = block.querySelectorAll('.onb-item')[1];
  result = { link: row.querySelector('a').getAttribute('href'), linkText: row.querySelector('a').textContent, waiting: row.querySelector('.onb-waiting')?.textContent ?? null };
}

// ----- task 881: point the Style rule item at an existing document -----
if (scenario === 'style-doc') {
  const done = { visible: true, items: open().items.map(i => (i.id === 'style-rule' ? { ...item('style-rule', 'Style rule accepted', 'done'), detail: 'The code style document is docs/CODE_STYLE.md.' } : i)) };
  const block = await projectChecklist('demo', { read: async () => ({ visible: true, items: open().items.map(i => (i.id === 'style-rule' ? { ...i, link: null } : i)) }),
    styleDocument: async path => { calls.push(['document', path]); if (path === 'nope.md') throw new Error('There is no file nope.md in the repository.'); return done; } });
  holder.append(block); document.body.append(holder);
  const row = () => block.querySelectorAll('.onb-item')[1];
  const toggle = row().querySelector('[data-part="checklist-style-document"]');
  const before = { buttons: row().querySelectorAll('button').map(b => b.textContent), links: row().querySelectorAll('a').length, form: row().querySelector('[data-part="checklist-style-form"]') !== null };
  toggle.click();
  const form = row().querySelector('[data-part="checklist-style-form"]');
  const input = form.querySelector('input');
  const opened = { form: form !== null, expanded: toggle.getAttribute('aria-expanded'), focus: document.activeElement === input };
  input.value = 'nope.md';
  form.querySelector('[data-part="checklist-style-save"]').click();
  await tick();
  const err = row().querySelector('[data-part="checklist-style-error"]');
  const rejected = { formKept: row().querySelector('[data-part="checklist-style-form"]') !== null, error: err.textContent, errorShown: !err.hidden, invalid: input.getAttribute('aria-invalid'), value: input.value, focus: document.activeElement === input };
  input.value = 'docs/CODE_STYLE.md';
  form.querySelector('[data-part="checklist-style-save"]').click();
  await tick();
  result = { calls, before, opened, rejected, after: describe(block).rows[1] };
}

console.log(JSON.stringify(result));
