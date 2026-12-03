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

console.log(JSON.stringify(result));
