// Runs the real Settings page (settings.js) against the shared fake DOM and a fake server, and drives the save bar (#859):
// no Save before a change, then one bar with the changes, a quiet Discard and one blue Save.
// Usage: node settings-harness.mjs <scenario> <js folder>. Prints one JSON object; SettingsSaveBarTests asserts on it.
import { FakeElement, FakeNode, FakeText } from './fakedom.mjs';

globalThis.Node = FakeNode;
globalThis.CSS = { escape: s => s };
const toasts = new FakeElement('div');
const askDialog = new FakeElement('dialog');
globalThis.document = {
  body: new FakeElement('body'), createElement: t => new FakeElement(t), createTextNode: t => new FakeText(t), createElementNS: (ns, t) => new FakeElement(t),
  getElementById: id => (id === 'toasts' ? toasts : id === 'dialog' ? askDialog : null), addEventListener() {}, removeEventListener() {}, hidden: false, activeElement: null,
};
document.body.parentNode = null;
globalThis.matchMedia = () => ({ matches: false, addEventListener() {} });

const draft = {
  repositoryFolder: 'C:\code\demo', key: 'demo', displayName: 'Demo', baseBranch: 'main', buildCommand: 'dotnet build', testCommand: 'dotnet test',
  writablePaths: ['src/**'], riskPaths: [], testPaths: [], context: [], trust: 'standard', taskSource: 'local', ado: {}, identity: { name: 'a', email: 'a@b.c' },
};
const sent = [];
globalThis.fetch = async (url, options = {}) => {
  const path = String(url).split('?')[0];
  if (options.method && options.method !== 'GET') sent.push({ method: options.method, path, body: options.body ? JSON.parse(options.body) : null });
  const account = { displayName: 'Ada Agent', uniqueName: 'ada@contoso.com', tagQuery: 'TAG', assignedQuery: 'MINE' };
  const checkLines = [{ status: 'ok', name: 'publisher', detail: 'github, pull requests go to acme/widgets (remote origin)' }, { status: 'fail', name: 'gh sign-in', detail: 'gh is not signed in (gh auth status failed)', fix: 'Run: gh auth login' }];
  const intake = { enabled: false, repository: '', labels: [], intervalMinutes: 15, intervalChoices: [5, 15], autoQueue: 'off', autoQueueChoices: ['off'], writeBack: { mode: 'off', modeChoices: ['off'], recent: [] }, last: null, lastState: '' };
  const body = path.endsWith('/intake-github') ? intake : path.endsWith('/publisher/github-check') ? checkLines : path.endsWith('/setup') ? draft : path.endsWith('/azure-devops/account') ? account : {};
  return { ok: true, status: 200, headers: { get: () => null }, text: async () => JSON.stringify(body) };
};

const [, , scenario, jsDir] = process.argv;
const { pathToFileURL } = await import('node:url');
const { join } = await import('node:path');
const page = await import(pathToFileURL(join(jsDir, 'settings.js')).href);
const tick = async () => { for (let i = 0; i < 10; i++) await new Promise(r => setImmediate(r)); };

if (scenario === 'publisher') draft.publisher = 'local';
if (scenario === 'publisher-github') draft.publisher = 'github';
if (scenario === 'ado-query') Object.assign(draft, { taskSource: 'azure-devops', ado: { organizationUrl: 'https://dev.azure.com/acme', project: 'Shop', auth: 'az', query: '' } });
const view = new FakeElement('div');
document.body.append(view);
await page.render({ view, key: 'demo', refreshState: async () => {} });
await tick();

const has = (el, c) => el.className.split(/\s+/).includes(c);
const buttons = () => view.querySelectorAll('button');
const saves = () => buttons().filter(b => /\bSave\b/.test(b.textContent) && !b.hidden);
const blue = () => buttons().filter(b => has(b, 'p') || has(b, 'primary')).map(b => b.textContent);
const bar = () => view.querySelector('[data-part="set-save-bar"]');
const field = label => view.querySelectorAll('label.field').find(f => f.querySelector('.lbl')?.textContent === label);
const state = () => ({
  saves: saves().map(b => b.textContent), blue: blue(), bar: bar()?.textContent ?? null,
  barButtons: bar() ? bar().querySelectorAll('button').map(b => `${b.className}|${b.textContent}`) : [],
  changed: view.querySelectorAll('.set-changed').map(e => e.querySelector('.lbl')?.textContent ?? e.id),
});
const type = (input, value) => { input.value = value; input.fire('input', {}); };

let result;
switch (scenario) {
  case 'bar': {
    const before = state();
    const helpers = buttons().filter(b => b.textContent === 'Check' || b.textContent === 'Detect from the repository').map(b => `${b.className}|${b.textContent}`);
    const branch = field('Base branch').querySelector('input');
    type(branch, 'develop');
    const one = state();
    type(view.querySelector('#project-display-name'), 'Demo shop');
    const two = state();
    // A click on Discard first blurs the field, which fires its change event: the button pressed must still work.
    const discardButton = bar().querySelector('[data-action="discard-settings"]');
    field('Base branch').querySelector('input').fire('change', {});
    const sameButton = bar()?.querySelector('[data-action="discard-settings"]') === discardButton;
    discardButton.click();
    await tick();
    const discarded = { ...state(), sameButton, branch: field('Base branch').querySelector('input').value, name: view.querySelector('#project-display-name').value, draftBranch: draft.baseBranch };
    type(field('Base branch').querySelector('input'), 'release');
    bar().querySelector('[data-action="save-settings"]').click();
    await tick();
    const saved = { ...state(), sent: sent.map(s => `${s.method} ${s.path} ${s.body?.baseBranch ?? s.body?.displayName ?? ''}`) };
    result = { before, helpers, one, two, discarded, saved };
    break;
  }
  case 'ado-query': {
    view.querySelector('[data-section="tasks"]').click();
    await tick();
    const notice = () => view.querySelector('[data-part="ado-unsaved"]');
    const account = view.querySelector('[data-part="ado-account"]').textContent;
    const before = notice().hidden;
    view.querySelectorAll('input').find(i => i.value === 'assigned').fire('change', {});
    const changed = { hidden: notice().hidden, text: notice().textContent };
    notice().querySelector('[data-action="save-query"]').click();
    await tick();
    result = { account, before, changed, after: notice().hidden, savedQuery: sent.find(s => s.method === 'PUT')?.body.ado.query };
    break;
  }
  case 'publisher': {
    // The "Where drafts go" card: GitHub next to local and Azure DevOps; choosing it runs the checks and warns that code leaves the computer.
    view.querySelector('[data-section="tasks"]').click();
    await tick();
    const card = () => view.querySelector('[data-part="publisher"]');
    const options = () => card().querySelectorAll('input').filter(i => i.getAttribute('type') === 'radio').map(i => `${i.value}|${i.disabled ? 'disabled' : 'enabled'}`);
    const before = { options: options(), checks: card().querySelector('[data-part="github-checks"]') === null, banner: card().querySelector('.banner') === null, posts: sent.length };
    card().querySelectorAll('input').find(i => i.value === 'github').fire('change', {});
    await tick();
    const picked = { checked: card().querySelectorAll('input').filter(i => i.checked).map(i => i.value), checks: card().querySelector('[data-part="github-checks"]')?.textContent ?? null, banner: card().querySelector('.banner')?.textContent ?? null,
      text: card().textContent, posts: sent.map(s => `${s.method} ${s.path}`) };
    card().querySelectorAll('input').find(i => i.value === 'local').fire('change', {});
    await tick();
    const back = { checks: card().querySelector('[data-part="github-checks"]') === null, banner: card().querySelector('.banner') === null };
    back.checked = card().querySelectorAll('input').filter(i => i.checked).map(i => i.value);
    result = { before, picked, back };
    break;
  }
  case 'publisher-github': {
    // A saved github publisher is shown as chosen, with its checks, and is not listed as an unknown type.
    view.querySelector('[data-section="tasks"]').click();
    await tick();
    const card = view.querySelector('[data-part="publisher"]');
    const radios = card.querySelectorAll('input').filter(i => i.getAttribute('type') === 'radio');
    result = { checked: radios.filter(i => i.checked).map(i => i.value), text: card.textContent, checks: card.querySelector('[data-part="github-checks"]')?.textContent ?? null,
      banner: card.querySelector('.banner') === null, posts: sent.map(s => `${s.method} ${s.path}`) };
    break;
  }
  case 'access': {
    // #308: the rare fields of "Access and safety" sit under one "More options" block that is part of the page.
    view.querySelector('[data-section="access"]').click();
    await tick();
    const more = view.querySelectorAll('details').find(d => has(d, 'set-more'));
    result = { more: !!more, inMore: more ? more.querySelectorAll('label.field').map(f => f.querySelector('.lbl')?.textContent) : [] };
    break;
  }
  default: throw new Error('unknown scenario ' + scenario);
}
console.log(JSON.stringify(result));
