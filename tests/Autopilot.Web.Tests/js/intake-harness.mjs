// Runs the real "GitHub issues" block (wwwroot/js/intakepanel.js) against the fake DOM and a fake fetch.
// Usage: node intake-harness.mjs <js folder> <stored write-back mode>. Prints one JSON object; IntakeSettingsTests asserts on it.
import { pathToFileURL } from 'node:url';
import { resolve } from 'node:path';
import { FakeNode, FakeText, FakeElement } from './fakedom.mjs';

const toasts = new FakeElement('div');
globalThis.Node = FakeNode;
globalThis.document = {
  createElement: t => new FakeElement(t),
  createTextNode: t => new FakeText(t),
  getElementById: id => (id === 'toasts' ? toasts : null),
  activeElement: null,
};
globalThis.setTimeout = () => 0;

const [, , srcDir, stored] = process.argv;
const view = { enabled: false, repository: null, labels: ['bug'], intervalMinutes: 30, intervalChoices: [15, 30, 60], last: null, imported: 0, readsWith: 'gh', closeOnMerge: false, autoQueue: 'master', autoQueueChoices: ['off', 'agent-ready', 'master'],
  writeBack: { mode: stored, modeChoices: ['off', 'preview', 'on'], fromCloseOnMerge: false, rules: ['released'], lastRun: { at: '2026-12-08T10:00:00Z', state: 'failed', summary: 'Failed: #7 released to github:acme/widgets#7: gh issue close failed (exit 1)' }, recent: [{ event: 'released', taskNumber: 7, externalId: 'github:acme/widgets#7', result: 'failing', error: 'gh issue close failed (exit 1)' }] } };
let sent = null;
globalThis.fetch = async (url, options = {}) => {
  if (options.method === 'PUT') sent = JSON.parse(options.body);
  return { ok: true, status: 200, headers: { get: () => null }, text: async () => JSON.stringify(view) };
};
const tick = async () => { for (let i = 0; i < 20; i++) await new Promise(r => setImmediate(r)); };

const { intakePanel } = await import(pathToFileURL(resolve(srcDir, 'intakepanel.js')).href);
const panel = intakePanel({ url: '/api/projects/demo/intake-github' });
await tick();
const box = panel.querySelector('[name="writeBack"]');
const last = panel.querySelector('[data-part="intake-writeback-last"]');
const result = { heading: panel.querySelector('h3').textContent, label: box.parentNode.textContent.trim(), options: box.children.length, last: last.textContent };
box.value = stored === 'on' ? 'off' : 'on';
panel.querySelector('[data-action="save-intake"]').click();
await tick();
console.log(JSON.stringify({ ...result, sent }));
