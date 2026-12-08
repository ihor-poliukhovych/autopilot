// Runs the real wwwroot/js/wizard.js (with a fake api.js, a fake window, a fake localStorage and a tiny fake DOM).
// Usage: node wizard-harness.mjs <scenario> <dir>. Prints one JSON object on stdout; WizardDraftTests asserts on it.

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
    this.className = ''; this.value = ''; this.dataset = {}; this.disabled = false; this.checked = false;
  }
  get textContent() { return this.children.map(c => c.textContent).join(''); }
  set textContent(v) { this.replaceChildren(); this.append(String(v)); }
  setAttribute(k, v) { this.attrs[k] = String(v); }
  getAttribute(k) { return this.attrs[k] ?? null; }
  removeAttribute(k) { delete this.attrs[k]; }
  addEventListener(type, fn) { (this.listeners[type] ??= []).push(fn); }
  focus() {}
  append(...items) {
    for (const item of items) {
      const node = item instanceof FakeNode ? item : new FakeText(item);
      node.remove(); node.parentNode = this; this.children.push(node);
    }
  }
  prepend(...items) {
    const nodes = items.map(item => (item instanceof FakeNode ? item : new FakeText(item)));
    for (const node of nodes) { node.remove(); node.parentNode = this; }
    this.children = [...nodes, ...this.children];
  }
  get firstChild() { return this.children[0] ?? null; }
  replaceChildren() { for (const c of this.children) c.parentNode = null; this.children = []; }
  get isConnected() { return true; }
  showModal() { this.open = true; }
  close() { this.open = false; }
}

// Events bubble from the target up through its parents, like input, change and click do in a browser.
const fire = (el, type) => {
  const ev = { type, target: el, key: '', preventDefault() {}, stopPropagation() {} };
  const out = [];
  for (let n = el; n; n = n.parentNode) for (const fn of n.listeners?.[type] ?? []) out.push(fn(ev));
  return out;
};

const elements = {};
globalThis.Node = FakeNode;
globalThis.document = {
  createElement: t => new FakeElement(t),
  createTextNode: t => new FakeText(t),
  getElementById: id => (elements[id] ??= new FakeElement('div')),
  activeElement: null,
  hidden: false,
};

// localStorage: a Map; `failWrites` makes every setItem throw like a full quota.
const store = new Map();
let failWrites = false;
globalThis.localStorage = {
  getItem: k => (store.has(k) ? store.get(k) : null),
  setItem: (k, v) => { if (failWrites) throw new Error('QuotaExceededError'); store.set(k, String(v)); },
  removeItem: k => { store.delete(k); },
};

// The window: capture listeners run before the others, stopImmediatePropagation ends the dispatch, a listener
// removed during a dispatch is not called (as in a browser).
const reg = { capture: {}, bubble: {} };
let hash = '#/new';
let asked = 0;
let answer = false;
const dispatch = (type, ev) => {
  let stopped = false;
  ev.stopImmediatePropagation = () => { stopped = true; };
  const list = [...(reg.capture[type] || []).map(f => ['capture', f]), ...(reg.bubble[type] || []).map(f => ['bubble', f])];
  for (const [phase, f] of list) {
    if (stopped) break;
    if (!(reg[phase][type] || []).includes(f)) continue;
    f(ev);
  }
  return ev;
};
const win = {
  location: { get hash() { return hash; }, set hash(v) { hash = v; dispatch('hashchange', {}); } },
  addEventListener(t, f, capture) { ((capture ? reg.capture : reg.bubble)[t] ||= []).push(f); },
  removeEventListener(t, f, capture) { const r = capture ? reg.capture : reg.bubble; r[t] = (r[t] || []).filter(x => x !== f); },
  confirm: () => { asked++; return answer; },
  scrollTo() {},
};
globalThis.window = win;
const listeners = () => ['hashchange', 'beforeunload'].reduce((n, t) => n + (reg.capture[t] || []).length + (reg.bubble[t] || []).length, 0);

const realSetTimeout = globalThis.setTimeout;
globalThis.setTimeout = (fn, ms) => realSetTimeout(fn, Math.min(ms, 1));
const settle = () => new Promise(r => realSetTimeout(r, 20));
// A clock the scenarios move by hand: Date.now and setInterval only advance on tick(ms).
let clock = Date.UTC(2026, 10, 29, 12, 0, 0);
Date.now = () => clock;
const intervals = new Map();
let nextInterval = 1;
globalThis.setInterval = (fn, ms) => { const id = nextInterval++; intervals.set(id, { fn, ms }); return id; };
globalThis.clearInterval = id => { intervals.delete(id); };
const tick = ms => { clock += ms; for (const { fn } of [...intervals.values()]) fn(); };

const [, , scenario, dir] = process.argv;
const base = 'file:///' + dir.replace(/\\/g, '/') + '/';
const wizard = await import(new URL('wizard.js', base).href);
const D = await import(new URL('wizard-draft.js', base).href);

// The fake api: the analysis of the folder, the checks (always passing) and the create call.
const calls = [];
const starts = [];  // the bodies of POST /projects/demo/onboarding/start
let checkRound = 0;
let failStep = null;  // the step number whose check fails
let failDetail = 'nope';  // the detail text of the failing check
let styleFacts = { facts: [{ name: 'editorconfig.indent_style', value: 'space', share: 0.9, examplePaths: ['a.cs'] }], unknown: 2 };
let holdChecks = false;  // when set, each check call waits until release() answers it
let holdProjects = false;  // when set, POST /projects waits until release() answers it
let holdAccount = false;  // when set, GET /claude/account waits until releaseAccount() answers it
const heldAccount = [];
const releaseAccount = async () => { while (heldAccount.length) heldAccount.shift()(); await settle(); };
let account = { loggedIn: true, email: 'me@example.com' };  // the answer of GET /claude/account; an Error is thrown
const held = [];
const release = async () => { while (held.length) held.shift()(); await settle(); };
globalThis.__api = {
  get: async path => {
    calls.push('GET ' + path);
    if (path === '/claude/account') { if (holdAccount) await new Promise(r => heldAccount.push(r)); if (account instanceof Error) throw account; return account; }
    if (path === '/onboarding/estimate') return { agentRuns: 1, maxSteps: 30, maxTokens: 200000 };
    throw new Error('unexpected ' + path);
  },
  post: async (path, body) => {
    calls.push('POST ' + path);
    if (path === '/wizard/analyze') {
      return {
        draft: {
          repositoryFolder: body.folder, baseBranch: 'main', key: 'demo', displayName: 'Demo', buildCommand: 'dotnet build', testCommand: 'dotnet test',
          writablePaths: ['src/**'], riskPaths: [], testPaths: [], context: [], taskSource: 'local', ado: { auth: 'pat' },
          identity: { name: 'Autopilot', email: 'autopilot@localhost' }, triage: { maxToolCalls: 10 }, implementer: { maxToolCalls: 10, allowedCommands: [] },
          reviewer: { maxToolCalls: 10, allowedCommands: [] }, maxFilesChanged: 6, maxSourceLinesChanged: 150, requireTestChange: false, repoAssets: 'none',
        },
        analysis: { baseBranch: null, key: null, displayName: null, build: null, test: null, writablePaths: [], riskPaths: [], context: [], needsInput: [], warnings: [], taskSource: null, agentCommands: [], gitAuthor: { name: 'Team Bot', email: 'bot@example.com' } },
        contextWarning: '',
      };
    }
    if (path === '/wizard/check' && holdChecks) await new Promise(r => held.push(r));
    if (path === '/wizard/check' && body.step === failStep) { checkRound++; return { passed: false, checks: [{ name: 'Broken check', status: 'fail', detail: failDetail, fix: 'fix it' }] }; }
    if (path === '/wizard/check') { checkRound++; return { passed: true, checks: [{ name: `Round ${checkRound}`, status: 'ok' }] }; }
    if (path === '/wizard/repo-assets') return { warning: 'Careful.', values: ['none', 'rules', 'rules+skills'], groups: [] };
    if (path === '/wizard/style-facts') return styleFacts;
    if (path === '/wizard/naming') return { problems: [], parts: [] };
    if (path === '/projects' && holdProjects) await new Promise(r => held.push(r));
    if (path === '/projects') return {};
    if (path === '/projects/demo/onboarding/start') { starts.push(body); return { state: 'running' }; }
    throw new Error('unexpected ' + path);
  },
  put: async path => { calls.push('PUT ' + path); return {}; },
};
const count = p => calls.filter(c => c === p).length;

const all = (el, out = []) => { for (const c of el.children || []) if (c instanceof FakeElement) { out.push(c); all(c, out); } return out; };
const button = (view, text) => all(view).find(e => e.tagName === 'button' && e.textContent === text);
const fieldInput = (view, label) => all(view).find(e => e.className === 'field' && e.children[0]?.textContent.startsWith(label))?.children[1];
const folderInput = view => all(view).find(e => e.tagName === 'input' && e.attrs['aria-label'] === 'Repository folder or git URL');
const click = async el => { await Promise.all(fire(el, 'click')); await settle(); };
const type = (el, value) => { el.value = value; fire(el, 'input'); };
const routed = [];
let stop = null;
// The app router: a non-capture hashchange listener added before the page, which leaves the page (its cleanup).
win.addEventListener('hashchange', () => { routed.push(hash); if (stop) { stop(); stop = null; } });
const goes = [];
const mount = async () => {
  const view = new FakeElement('div');
  stop = await wizard.render({ view, go: p => goes.push(p), refreshState: async () => ({}) });
  await settle(); // the account check answers before a scenario clicks Analyze
  return view;
};
const analyze = async (view, folder) => { type(folderInput(view), folder); await click(button(view, 'Analyze the folder')); };
// The five check steps, then the three evidence steps (no check), up to the summary. `stopBefore` leaves the last Continue unpressed.
const toSummary = async (view, stopBefore = false) => {
  for (let i = 0; i < 5; i++) await click(button(view, 'Check and continue'));
  await click(button(view, 'Continue'));
  await click(button(view, 'Continue'));
  if (!stopBefore) await click(button(view, 'Continue to the summary'));
};
const toReview = view => click(button(view, 'Show everything on one page'));
const toSteps = view => click(button(view, 'Go through the settings step by step'));
const saved = folder => { const v = store.get(D.draftKey(folder)); return v ? JSON.parse(v) : null; };

let result;
switch (scenario) {
  case 'save-restore-create': {
    let view = await mount();
    const offerAtFirst = !!button(view, 'Continue where you left off');
    await analyze(view, 'C:\\code\\Demo\\');
    const firstMode = saved('c:/code/demo')?.mode;
    await toReview(view);
    const first = saved('c:/code/demo');
    type(fieldInput(view, 'Display name'), 'Edited name');
    const afterEdit = saved('C:/Code/Demo')?.draft?.displayName;
    stop(); stop = null;
    const before = { analyze: count('POST /wizard/analyze'), checks: count('POST /wizard/check') };

    // Come back: the most recent folder is offered and restored without a new analysis or check run.
    view = await mount();
    await click(button(view, 'Continue where you left off'));
    const restored = {
      analyze: count('POST /wizard/analyze'), checks: count('POST /wizard/check'),
      displayName: fieldInput(view, 'Display name')?.value, fromEarlier: view.textContent.includes('From earlier'),
      earlierRound: view.textContent.includes('Round 1'), createEnabled: !button(view, 'Add this project').disabled,
    };

    // Create runs the checks again first, then POST /projects; the saved draft and the guard are gone.
    await click(button(view, 'Add this project'));
    result = {
      offerAtFirst, firstMode, first: first && { mode: first.mode, folder: first.folder, displayName: first.draft.displayName, hasAnalysis: !!first.analysis, checkSteps: first.checks.map(c => c[0]) },
      afterEdit, before, restored,
      afterCreate: { checks: count('POST /wizard/check'), projects: count('POST /projects'), order: calls.slice(-2), saved: saved('c:/code/demo'), last: store.get(D.LAST_FOLDER) ?? null, listeners: listeners(), goes },
    };
    break;
  }
  case 'typed-folder': {
    let view = await mount();
    await analyze(view, '/home/me/app');
    stop(); stop = null;
    store.delete(D.LAST_FOLDER);
    view = await mount();
    const offerEmpty = !!button(view, 'Continue where you left off');
    type(folderInput(view), '/home/me/other');
    const offerOther = !!button(view, 'Continue where you left off');
    type(folderInput(view), '/home/me/app/');
    const offerTyped = !!button(view, 'Continue where you left off');
    stop(); stop = null;
    result = { offerEmpty, offerOther, offerTyped };
    break;
  }
  case 'guard': {
    const view = await mount();
    const unload = () => { let p = false; dispatch('beforeunload', { preventDefault() { p = true; } }); return p; };
    const o = { folderUnload: unload() };
    win.location.hash = '#/projects';           // nothing to lose on the folder step: no question, the router leaves
    o.folderStep = { asked, hash, routed: routed.length };
    // Back on the wizard with a draft (review page).
    hash = '#/new';
    const view2 = await mount();
    await analyze(view2, 'C:\\code\\demo');
    type(fieldInput(view2, 'Display name'), 'Mine');
    o.reviewUnload = unload();
    answer = false;
    win.location.hash = '#/p/x/tasks';           // declined: stays on the wizard, the router never ran, the edit is there
    o.declined = { asked, hash, routed: routed.length, displayName: fieldInput(view2, 'Display name')?.value, stillMounted: stop !== null };
    answer = true;
    win.location.hash = '#/projects';            // confirmed: the router leaves and the page removes its guard
    o.confirmed = { asked, hash, routed: routed.length, listeners: listeners() };
    o.kept = saved('c:/code/demo')?.draft?.displayName;
    result = o;
    void view;
    break;
  }
  case 'start-again': {
    const view = await mount();
    await analyze(view, 'C:\\code\\demo');
    const before = !!saved('c:/code/demo');
    const pending = fire(button(view, 'Choose another folder (start again)'), 'click');
    await settle();
    await click(button(elements.dialog, 'Start again'));
    await Promise.all(pending); await settle();
    result = { before, after: saved('c:/code/demo'), folderStep: !!folderInput(view), offer: !!button(view, 'Continue where you left off'), unload: (() => { let p = false; dispatch('beforeunload', { preventDefault() { p = true; } }); return p; })() };
    stop();
    break;
  }
  case 'quota': {
    failWrites = true;
    let view = await mount();
    await analyze(view, 'C:\\code\\demo');
    await toReview(view);
    const review = !!button(view, 'Add this project');
    type(fieldInput(view, 'Display name'), 'In memory');
    stop(); stop = null;
    view = await mount();
    const offer = !!button(view, 'Continue where you left off');
    if (offer) await click(button(view, 'Continue where you left off'));
    result = { review, stored: store.size, offer, displayName: fieldInput(view, 'Display name')?.value ?? null, analyze: count('POST /wizard/analyze') };
    stop();
    break;
  }
  case 'review-outdated-and-running': {
    // The first full run passes; a field edit then marks the shown results out of date and disables Create.
    const view = await mount();
    await analyze(view, 'C:\\code\\demo');
    await toReview(view);
    const create = () => button(view, 'Add this project');
    const text = () => view.textContent;
    const afterRun = { outdated: text().includes('Out of date'), createEnabled: !create().disabled, round: text().includes('Round 1') };
    type(fieldInput(view, 'Display name'), 'Edited');
    const afterEdit = { outdated: text().includes('Out of date'), editedText: text().includes('A value changed after these checks ran'), shownRound: text().includes('Round 1'), noPassedVerdict: !text().includes('All checks passed'), createEnabled: !create().disabled };
    type(fieldInput(view, 'Display name'), 'Edited again');
    const markers = all(view).filter(e => e.attrs['data-part'] === 'check-verdict' && e.textContent.includes('Out of date')).length;
    const greyed = all(view).some(e => e.className === 'outdated');

    // Run the checks again, held open: Create is disabled and the progress line counts the elapsed time.
    holdChecks = true;
    const pending = fire(button(view, 'Run the checks again'), 'click');
    await settle();
    const during = { createDisabled: create().disabled, outdated: text().includes('Out of date'), start: text().includes('Checking… 0 s'), timers: intervals.size };
    tick(5000);
    during.after5 = text().includes('Checking… 5 s');
    tick(75000);
    during.after80 = text().includes('Checking… 1 min 20 s');
    // Pressing Create during the run does nothing: no second check, no project.
    const checksBefore = count('POST /wizard/check');
    await Promise.all(fire(create(), 'click'));
    during.createIgnored = count('POST /wizard/check') === checksBefore && count('POST /projects') === 0;
    await release(); await Promise.all(pending); await settle();
    const done = { createEnabled: !create().disabled, outdated: text().includes('Out of date'), round: text().includes('Round 2'), checking: text().includes('Checking…'), timers: intervals.size };
    tick(5000);
    done.stillNoChecking = !text().includes('Checking…');

    // An edit while the checks run: the results that arrive are marked out of date and Create stays disabled.
    const again = fire(button(view, 'Run the checks again'), 'click');
    await settle();
    type(fieldInput(view, 'Display name'), 'Changed while running');
    const duringEditCreateDisabled = create().disabled;
    await release(); await Promise.all(again); await settle();
    const editedDuringRun = { duringEditCreateDisabled, createEnabled: !create().disabled, outdated: text().includes('Out of date'), round: text().includes('Round 3') };
    stop();
    result = { afterRun, afterEdit, markers, greyed, during, done, editedDuringRun };
    break;
  }
  case 'summary-identity-confirm': {
    // The summary asks who the agent commits as while the placeholder is set; the repository's git author is one choice.
    const view = await mount();
    await analyze(view, 'C:\code\demo');
    await toSummary(view);
    const use = () => all(view).find(e => e.attrs['data-part'] === 'identity-use-git');
    const keep = () => all(view).find(e => e.attrs['data-part'] === 'identity-keep');
    const o = { askedFirst: !!use(), offersGitAuthor: use()?.textContent.includes('Team Bot <bot@example.com>') ?? false, createEnabledBefore: !button(view, 'Add this project').disabled };
    await click(keep());
    o.askedAfterKeep = !!use();
    result = o;
    break;
  }
  case 'summary-identity-use-git': {
    const view = await mount();
    await analyze(view, 'C:\code\demo');
    await toSummary(view);
    await click(all(view).find(e => e.attrs['data-part'] === 'identity-use-git'));
    const o = { askedAfter: !!all(view).find(e => e.attrs['data-part'] === 'identity-confirm' && e.children.length), summaryShowsAuthor: view.textContent.includes('Team Bot <bot@example.com>') };
    const pressing = fire(button(view, 'Add this project'), 'click');
    await settle(); await Promise.all(pressing); await settle();
    o.created = count('POST /projects');
    result = o;
    break;
  }
  case 'summary-running': {
    const view = await mount();
    await analyze(view, 'C:\\code\\demo');
    await toSummary(view, true);
    holdChecks = true;
    const toSummaryRun = fire(button(view, 'Continue to the summary'), 'click');
    await settle();
    const create = () => button(view, 'Add this project');
    const o = { onSummary: !!create(), firstRunDisabled: create()?.disabled ?? null, firstRunElapsed: view.textContent.includes('Checking… 0 s') };
    tick(12000);
    o.firstRunElapsed12 = view.textContent.includes('Checking… 12 s');
    await release(); await Promise.all(toSummaryRun); await settle();
    o.enabledAfterPass = !create().disabled;
    o.timersAfter = intervals.size;
    const pressing = fire(create(), 'click');
    await settle();
    o.disabledWhileCreateChecks = create().disabled;
    o.projectsDuring = count('POST /projects');
    await release(); await Promise.all(pressing); await settle();
    o.projectsAfter = count('POST /projects');
    result = o;
    break;
  }
  case 'review-create-posting':
  case 'summary-create-posting': {
    // Create passes its checks and POST /projects is held: Create (and Run the checks again) stay disabled, a second press does nothing.
    const view = await mount();
    await analyze(view, 'C:\\code\\demo');
    if (scenario === 'review-create-posting') await toReview(view);
    if (scenario === 'summary-create-posting') {
      await toSummary(view);
    }
    const create = () => button(view, 'Add this project');
    const recheck = () => button(view, 'Run the checks again');
    const o = { enabledBefore: !create().disabled };
    holdProjects = true;
    const first = fire(create(), 'click');
    await settle();
    o.projectsPosting = count('POST /projects');
    o.createDisabledWhilePosting = create().disabled;
    o.recheckDisabledWhilePosting = recheck() ? recheck().disabled : null;
    const checks = count('POST /wizard/check');
    const second = fire(create(), 'click');
    await settle();
    o.secondPressChecks = count('POST /wizard/check') - checks;
    o.secondPressProjects = count('POST /projects');
    await release(); await Promise.all(first); await Promise.all(second); await settle();
    o.projectsAfter = count('POST /projects');
    o.goes = goes;
    result = o;
    break;
  }
  case 'analysis-skip':
  case 'summary-analysis-skip': {
    // The wizard has no analysis block on the review page or the summary; adding the project starts no analysis.
    const view = await mount();
    await analyze(view, 'C:\\code\\demo');
    if (scenario !== 'summary-analysis-skip') await toReview(view);
    if (scenario === 'summary-analysis-skip') {
      await toSummary(view);
    }
    const parts = all(view).map(e => e.attrs['data-part']);
    const o = {
      analysisParts: parts.filter(p => typeof p === 'string' && p.includes('analysis')),
      analysisText: /Analysis of the repository|onboarding analysis/i.test(view.textContent),
      estimateCalls: count('GET /onboarding/estimate'),
    };
    await click(button(view, 'Add this project'));
    o.projects = count('POST /projects');
    o.starts = starts;
    o.order = calls.filter(c => c.startsWith('POST /projects'));
    o.goes = goes;
    result = o;
    break;
  }
  case 'views': {
    // Default step by step; switching keeps the draft and the results; the summary links to a failing step; new drafts open in the stored view.
    const view = await mount();
    await analyze(view, 'C:\\code\\demo');
    const li = () => all(view).filter(e => e.tagName === 'li' && e.parentNode?.className === 'steps').map(e => e.textContent);
    const o = {
      defaultSteps: { stepCount: view.textContent.includes('Step 1 of 9'), strip: li(), link: !!button(view, 'Show everything on one page'), addButton: !!button(view, 'Add this project'), stored: store.get('autopilot.wizard.view') ?? null, checks: count('POST /wizard/check') },
    };
    // the check result renders right below the step's fields, before the buttons
    await click(button(view, 'Check and continue')); // the check passes and step 2 opens
    await click(button(view, 'Back'));              // step 1 shows its last result below the fields
    const live = all(view).find(e => e.attrs['aria-live'] === 'polite');
    const sibling = live.parentNode.children[live.parentNode.children.indexOf(live) + 1];
    o.resultBelowFields = { hasResult: live.textContent.includes('Round 1'), nextIsButtons: sibling?.className === 'row' };
    type(fieldInput(view, 'Display name'), 'Kept name');
    await toReview(view);
    o.review = { displayName: fieldInput(view, 'Display name')?.value, backLink: !!button(view, 'Go through the settings step by step'), stored: store.get('autopilot.wizard.view') };
    await toSteps(view);
    o.back = { displayName: fieldInput(view, 'Display name')?.value, lastResult: view.textContent.includes('Last check passed') && view.textContent.includes('Round 1'), stored: store.get('autopilot.wizard.view') };
    await click(button(view, 'Check and continue'));
    o.back.passedStrip = all(view).some(e => e.tagName === 'li' && e.className === 'done');
    // a failing check blocks "Check and continue" and shows next to the fields
    failStep = 2;
    await click(button(view, 'Check and continue'));
    await click(button(view, 'Check and continue'));
    o.failing = { stillStep2: view.textContent.includes('Step 2 of 9'), shown: view.textContent.includes('Broken check') && view.textContent.includes('Something needs fixing') };
    stop();
    result = o;
    break;
  }
  case 'views-summary': {
    // A restored draft whose step 3 last failed: the summary lists it with a link to that step and no Add button.
    let view = await mount();
    await analyze(view, 'C:\\code\\demo');
    await toSummary(view);
    const allPass = { addEnabled: !button(view, 'Add this project').disabled, todo: all(view).some(e => e.attrs['data-part'] === 'summary-todo') };
    stop(); stop = null;
    const key = D.draftKey('c:/code/demo');
    const record = JSON.parse(store.get(key));
    record.checks = record.checks.map(([id, r]) => (id === 3 ? [id, { passed: false, checks: [{ name: 'Broken check', status: 'fail', detail: 'nope', fix: 'fix it' }] }] : [id, r]));
    record.passed = record.passed.filter(id => id !== 3);
    record.step = 9;
    store.set(key, JSON.stringify(record));
    view = await mount();
    await click(button(view, 'Continue where you left off'));
    const todo = all(view).find(e => e.attrs['data-part'] === 'summary-todo');
    const links = todo ? all(todo).filter(e => e.tagName === 'button').map(e => e.textContent) : [];
    const o = { allPass, links, addButton: !!button(view, 'Add this project'), reason: view.textContent.includes('Last check failed') };
    await click(all(todo).find(e => e.tagName === 'button'));
    o.jumped = { onStep3: view.textContent.includes('Step 3 of 9'), failureShown: view.textContent.includes('Broken check') };
    stop();
    result = o;
    break;
  }
  case 'views-new-draft': {
    // The stored view (review) is used by a new draft; with storage that throws, and with nothing stored, it is step by step.
    const view = await mount();
    await analyze(view, 'C:\\code\\demo');
    const first = !!button(view, 'Show everything on one page');
    await toReview(view);
    const pending = fire(button(view, 'Choose another folder (start again)'), 'click');
    await settle();
    await click(button(elements.dialog, 'Start again'));
    await Promise.all(pending); await settle();
    await analyze(view, 'C:\\code\\other');
    const inReview = !!button(view, 'Go through the settings step by step') && !!button(view, 'Add this project');
    store.delete('autopilot.wizard.view');
    const p2 = fire(button(view, 'Choose another folder (start again)'), 'click');
    await settle();
    await click(button(elements.dialog, 'Start again'));
    await Promise.all(p2); await settle();
    await analyze(view, 'C:\\code\\third');
    const noneStored = !!button(view, 'Show everything on one page');
    // a throwing localStorage: no error, step by step
    Object.defineProperty(globalThis, 'localStorage', { get() { throw new Error('SecurityError'); }, configurable: true });
    await toReview(view);
    const switched = !!button(view, 'Go through the settings step by step');
    stop();
    result = { first, inReview, noneStored, switched };
    break;
  }
  case 'check-output':
  case 'check-output-no-clipboard': {
    // A failing check with a long detail: headline and explanation show at once, the full output is in a closed block with a Copy button.
    const copied = [];
    const clipboard = scenario === 'check-output' ? { writeText: async t => { copied.push(t); } } : undefined;
    Object.defineProperty(globalThis, 'navigator', { value: { clipboard }, configurable: true, writable: true });
    failStep = 2;
    failDetail = [
      'python -m pytest failed (exit code 3) on a clean checkout',
      '        | INTERNALERROR> ModuleNotFoundError: No module named \'requests\'',
      '        | second output line',
      '        > pytest exit code 3: internal error',
      '        > dependencies are probably not installed, add a setup command',
      '        Full log: C:\\logs\\test.log',
    ].join('\n');
    const view = await mount();
    await analyze(view, 'C:\\code\\demo');
    await click(button(view, 'Check and continue'));
    await click(button(view, 'Check and continue'));
    const part = name => all(view).filter(e => e.attrs['data-part'] === name);
    const block = part('check-output')[0];
    const copyButton = part('copy-output')[0];
    const before = part('copy-status')[0]?.textContent;
    if (copyButton) await click(copyButton);
    result = {
      headline: part('check-headline')[0]?.textContent,
      explanations: part('check-explanation').map(e => e.textContent),
      blockTag: block?.tagName, blockOpen: block ? !!block.attrs.open : null,
      summary: block?.children[0]?.textContent,
      outputText: part('output-text')[0]?.textContent,
      copyLabel: copyButton?.textContent, statusBefore: before, statusAfter: part('copy-status')[0]?.textContent, copied,
    };
    stop();
    break;
  }
  case 'account-held': {
    // The /claude/account answer is pending: Analyze stays on and works at once; the answer is read once, in the background.
    holdAccount = true;
    const view = await mount();
    const btn = () => button(view, 'Analyze the folder');
    const o = { duringDisabled: btn().disabled, duringState: all(view).find(e => e.attrs['data-part'] === 'account-state').textContent };
    type(folderInput(view), 'C:\\code\\demo');
    await click(btn());
    o.duringAnalyzePosts = count('POST /wizard/analyze');
    o.accountCallsDuring = count('GET /claude/account');
    holdAccount = false;
    await releaseAccount();
    o.accountCalls = count('GET /claude/account');
    stop();
    result = o;
    break;
  }
  case 'account-blocked-click': {
    // Signed out: Analyze still works (the analysis needs no sign-in); the notice stays.
    account = { loggedIn: false, problem: 'Claude Code is not signed in on this computer.', signInCommand: 'claude auth login' };
    const view = await mount();
    const btn = button(view, 'Analyze the folder');
    type(folderInput(view), 'C:\\code\\demo');
    await click(btn);
    result = { disabled: btn.disabled, posts: count('POST /wizard/analyze') };
    stop();
    break;
  }
  case 'account-cached': {
    // A signed-in answer is kept for ten minutes: coming back to the folder step (or opening the page again) reads nothing.
    let view = await mount();
    const first = count('GET /claude/account');
    await analyze(view, 'C:\\code\\demo');
    const pending = fire(button(view, 'Choose another folder (start again)'), 'click');
    await settle();
    await click(button(elements.dialog, 'Start again'));
    await Promise.all(pending); await settle();
    const afterBack = count('GET /claude/account');
    stop(); stop = null;
    view = await mount();
    const afterReopen = count('GET /claude/account');
    tick(11 * 60 * 1000);
    stop(); stop = null;
    view = await mount();
    const afterExpiry = count('GET /claude/account');
    stop();
    result = { first, afterBack, afterReopen, afterExpiry };
    break;
  }
  case 'name-kept-on-change-event': {
    // A value set by a change event only (no keystroke) reaches the draft: it survives "Show everything on one page".
    const view = await mount();
    await analyze(view, 'C:\\code\\demo');
    const input = fieldInput(view, 'Display name');
    input.value = 'Motionly';
    fire(input, 'change');
    await toReview(view);
    const review = fieldInput(view, 'Display name')?.value;
    await toSteps(view);
    result = { review, back: fieldInput(view, 'Display name')?.value };
    stop();
    break;
  }
  case 'tabs-and-analyze-again': {
    // Every step tab opens its step; "Analyze again" reads the same folder again and drops the edits.
    const view = await mount();
    await analyze(view, 'C:\\code\\demo');
    const tabs = all(view).filter(e => e.tagName === 'button' && e.className.includes('step-tab')).map(e => e.textContent);
    await click(all(view).find(e => e.className.includes('step-tab') && e.textContent === '3. Paths'));
    const onStep3 = view.textContent.includes('Step 3 of 9');
    await click(all(view).find(e => e.className.includes('step-tab') && e.textContent === '1. Folder'));
    type(fieldInput(view, 'Display name'), 'Edited');
    const pending = fire(button(view, 'Analyze again'), 'click');
    await settle();
    await click(button(elements.dialog, 'Analyze again'));
    await Promise.all(pending); await settle();
    result = { tabs, onStep3, analyzed: count('POST /wizard/analyze'), displayName: fieldInput(view, 'Display name')?.value, folderStep: !!folderInput(view), buttons: [!!button(view, 'Choose another folder (start again)'), !!button(view, 'Analyze again')], noCheckThis: !button(view, 'Check this step') };
    stop();
    break;
  }
  case 'account-signed-in':
  case 'account-not-signed-in':
  case 'account-unknown':
  case 'account-check-again':
  case 'account-status-timeout':
  case 'account-probe-timeout':
  case 'account-cli-missing':
  case 'account-not-boolean':
  case 'account-real-call-failed': {
    if (scenario === 'account-not-signed-in' || scenario === 'account-check-again') account = { loggedIn: false, problem: 'Claude Code is not signed in on this computer.', signInCommand: 'claude auth login' };
    if (scenario === 'account-status-timeout') account = { loggedIn: false, problem: '"claude auth status" did not answer in 30 seconds.' };
    if (scenario === 'account-probe-timeout') account = { loggedIn: false, problem: 'The profile says signed in, but a real call failed: Claude Code did not answer in 90 seconds.' };
    if (scenario === 'account-cli-missing') account = { loggedIn: false, problem: 'Claude Code was not found ("claude"). Install it or put claude on PATH.' };
    if (scenario === 'account-not-boolean') account = { loggedIn: 'true', email: 'me@example.com' };
    if (scenario === 'account-real-call-failed') account = { loggedIn: false, problem: 'The profile says signed in, but a real call failed: Invalid API key · Please run /login' };
    if (scenario === 'account-unknown') account = new Error('claude was not found on PATH');
    const view = await mount();
    await settle();
    const text = () => view.textContent;
    const part = name => all(view).find(e => e.attrs['data-part'] === name);
    const state = () => ({
      notice: !!part('account-notice')?.firstChild, text: part('account-notice')?.textContent ?? '',       analyzeDisabled: button(view, 'Analyze the folder').disabled, state: part('account-state')?.textContent ?? '', checkAgain: !!button(view, 'Check again'), signIn: !!button(view, 'Sign in'),
      commandBox: all(view).some(e => e.className === 'copy-box'), claimsSignedIn: /is signed in|signed in\./i.test(part('account-notice')?.textContent ?? ''),
    });
    const o = { first: state(), accountCalls: count('GET /claude/account'), otherCalls: calls.filter(c => c !== 'GET /claude/account') };
    if (scenario === 'account-check-again') {
      account = { loggedIn: true, email: 'me@example.com' };
      await click(button(view, 'Check again'));
      o.after = state();
      o.accountCallsAfter = count('GET /claude/account');
      await analyze(view, 'C:\\code\\demo');
      o.analyzed = count('POST /wizard/analyze');
    }
    stop();
    result = o;
    break;
  }
  case 'fact-steps':
  case 'fact-steps-empty': {
    // Task 321: after the five check steps come Conventions, Repository assets and Style facts, then the summary. No analysis is started.
    if (scenario === 'fact-steps-empty') styleFacts = { facts: [], unknown: 4 };
    const view = await mount();
    await analyze(view, 'C:\\code\\demo');
    for (let i = 0; i < 5; i++) await click(button(view, 'Check and continue'));
    const heading = () => all(view).find(e => e.tagName === 'h2' && e.textContent.startsWith('Step '))?.textContent ?? null;
    const o = { checksBefore: count('POST /wizard/check'), steps: [] };
    const here = () => ({ heading: heading(), count: all(view).find(e => e.attrs['data-part'] === 'step-count')?.textContent ?? null, back: !!button(view, 'Back'), assetsCall: count('POST /wizard/repo-assets'), factsCall: count('POST /wizard/style-facts') });
    o.steps.push(here());
    await click(button(view, 'Continue'));
    o.steps.push(here());
    await click(button(view, 'Continue'));
    o.steps.push(here());
    o.facts = { rows: all(view).filter(e => e.attrs['data-part'] === 'style-fact').map(e => e.textContent), empty: all(view).some(e => e.attrs['data-part'] === 'style-facts-empty'), unknown: all(view).find(e => e.attrs['data-part'] === 'style-facts-unknown')?.textContent ?? null, last: !!button(view, 'Continue to the summary') };
    await click(button(view, 'Back'));
    o.backTo = heading();
    await click(button(view, 'Continue'));
    await click(button(view, 'Continue to the summary'));
    o.summary = { add: !!button(view, 'Add this project'), checksAfter: count('POST /wizard/check'), starts: starts.length, onboardingCalls: calls.filter(c => c.includes('onboarding')).length };
    result = o;
    break;
  }
  default: throw new Error('unknown scenario ' + scenario);
}
console.log(JSON.stringify(result));
process.exit(0);
