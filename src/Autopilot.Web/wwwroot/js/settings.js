import { get, post, put } from './api.js';
import { h, clear, toast, busy, badge, field } from './dom.js';
import { connectAzureDevOps } from './connect.js';
import { importPanel } from './importpanel.js';
import { repoAssetsBlock } from './repoassets.js';
import { STEPS, TRUST_LEVELS, trustField, runChecks, gateLimitProblems } from './setupform.js';

const base = key => `/projects/${encodeURIComponent(key)}`;

/**
 * The groups of the Settings page, built from the existing sections: the Merging note, the wizard steps
 * (by step id) and the Context documents editor. Each group gets a header band on the right and a 36px row
 * in the left column.
 */
export const SETTINGS_GROUPS = [
  { id: 'merging', title: 'Merging', steps: [] },
  { id: 'repository', title: 'Repository', steps: [1, 2] },
  { id: 'task-source', title: 'Task source', steps: [4] },
  { id: 'agent', title: 'Agent and paths', steps: [3, 5] },
  { id: 'claude', title: 'Claude Code account', steps: [] },
  { id: 'repo-assets', title: 'Repository assets', steps: [] },
  { id: 'context', title: 'Context documents', steps: [] },
];

const trustLabel = value => (TRUST_LEVELS.find(([v]) => v === value) || [value, value || 'not set'])[1];
const sourceLabel = draft => (draft.taskSource === 'local' ? 'Local' : 'Azure DevOps');

/** The stats strip items: [label, value], all taken from the loaded setup draft (no extra request). */
export function settingsStats(draft) {
  return [
    ['Base branch', draft.baseBranch || 'not set'],
    ['Task source', sourceLabel(draft)],
    ['Trust', trustLabel(draft.trust)],
    ['Gate', `${draft.maxFilesChanged} files, ${draft.maxSourceLinesChanged} lines outside tests`],
    ['Context', `${(draft.context || []).length} paths`],
  ];
}

/** The short value shown next to each group in the left column. */
function groupValue(id, draft) {
  switch (id) {
    case 'merging': return 'by a person';
    case 'repository': return draft.baseBranch || '';
    case 'task-source': return sourceLabel(draft);
    case 'agent': return `trust ${trustLabel(draft.trust).toLowerCase()}`;
    case 'repo-assets': return draft.repoAssets || 'none';
    case 'claude': return 'this computer';
    default: return `${(draft.context || []).length} paths`;
  }
}

function statsStripFor(draft) {
  return h('div', { class: 'stats-strip settings-stats', role: 'group', 'aria-label': 'Settings summary' },
    ...settingsStats(draft).map(([label, value]) => h('span', { class: 'settings-stat' }, h('span', { class: 'settings-stat-label' }, label), h('b', {}, String(value)))));
}

export async function render({ view, key, refreshState }) {
  const draft = await get(`${base(key)}/setup`);
  const mode = 'edit';
  const original = { ...draft };

  const bands = {};
  const right = h('div', { class: 'app-right settings-groups' });
  for (const g of SETTINGS_GROUPS) {
    const band = h('h2', { class: 'set-band', id: `settings-${g.id}`, tabindex: '-1' }, g.title);
    const body = h('div', { class: 'set-group-body' });
    bands[g.id] = { band, body };
    right.append(h('section', { class: 'set-group', 'aria-labelledby': `settings-${g.id}` }, band, body));
  }

  bands.merging.body.append(h('section', { class: 'card' },
    h('p', {}, badge('merged by a person', 'ok'), ' The agent never merges. It ends every run with a draft; a person reviews and merges it in their own tool. This cannot be switched off.')));
  bands['task-source'].body.append(h('section', { class: 'card' },
    h('h3', {}, 'Current source'),
    h('p', {}, draft.taskSource === 'local'
      ? 'Local tasks: written and kept in this tool.'
      : `Azure DevOps: ${draft.ado.organizationUrl} / ${draft.ado.project}. Only names of environment variables are stored; the secrets are not.`),
    draft.taskSource === 'local' ? connectAzureDevOps(draft) : h('div', { class: 'stack' }, h('p', { class: 'muted small' }, 'Change it in the section "Task source" below.'), importPanel(key))));

  bands.claude.body.append(claudeAccountBlock());

  bands['repo-assets'].body.append(h('section', { class: 'card stack' },
    h('div', { class: 'purpose' }, 'The repository\'s own agent files that were found, and which of them the agent may see. Nothing changes until you press Save.'),
    repoAssetsBlock(draft, { projectKey: key })));

  for (const def of STEPS) {
    const group = SETTINGS_GROUPS.find(g => g.steps.includes(def.id));
    const results = h('div', { 'aria-live': 'polite' });
    const checkBtn = h('button', { type: 'button' }, 'Check');
    checkBtn.addEventListener('click', () => busy(checkBtn, () => runChecks(def.id, draft, results, { projectKey: key })));
    bands[group.id].body.append(h('section', { class: 'card stack' },
      h('h3', {}, def.title), h('div', { class: 'purpose' }, def.purpose), def.build(draft, { mode }),
      def.id === 5 ? trustField(draft) : null,
      h('div', {}, checkBtn), results));
  }

  const nav = h('nav', { class: 'card set-nav', 'aria-label': 'Settings groups' },
    ...SETTINGS_GROUPS.map(g => h('button', { type: 'button', class: 'set-row', onclick: () => { bands[g.id].band.scrollIntoView({ block: 'start' }); bands[g.id].band.focus({ preventScroll: true }); } },
      h('span', { class: 'set-row-name' }, g.title), h('span', { class: 'set-row-value' }, groupValue(g.id, draft)))));
  const left = h('div', { class: 'app-left settings-left' }, nav,
    h('p', { class: 'hint' }, 'The same steps as the setup wizard. Each section can be checked on its own; nothing is saved until you press Save.'));
  let strip = statsStripFor(draft);
  view.append(h('div', { class: 'settings-page', 'data-page': 'settings' }, strip, h('div', { class: 'app-layout settings-layout' }, left, right)));

  const saveResult = h('div');
  const save = h('button', { class: 'primary', type: 'button' }, 'Save settings');
  save.addEventListener('click', () => busy(save, async () => {
    clear(saveResult);
    try {
      const limitProblems = gateLimitProblems(draft, original);
      if (limitProblems.length) {
        saveResult.append(h('div', { class: 'banner bad' }, h('b', {}, 'Not saved. '), ...limitProblems.map(p => h('div', {}, p))));
        return;
      }
      await put(`${base(key)}/setup`, draft);
      await refreshState();
      const next = statsStripFor(draft);
      strip.replaceWith(next);
      strip = next;
      toast('Saved.');
    } catch (e) {
      saveResult.append(h('div', { class: 'banner bad' }, h('b', {}, 'Not saved. '), ...(e.problems || [e.message]).map(p => h('div', {}, p))));
    }
  }));
  left.append(h('div', { class: 'card set-save stack' }, save, saveResult));

  await contextEditor(bands.context.body, key, draft);
}

const LOGIN_POLL_MS = 3000;
const LOGIN_WAIT_MS = 5 * 60 * 1000;

/**
 * The Claude Code sign-in of this computer: every agent run of every project uses it. "Sign in again" opens
 * "claude auth login" in a console window; the person signs in there and in the browser, then the block
 * reads the account again until it changes.
 */
export function claudeAccountBlock() {
  const status = h('div', { 'aria-live': 'polite' }, h('p', { class: 'muted' }, 'Reading the sign-in...'));
  const show = account => {
    clear(status);
    status.append(account.loggedIn
      ? h('p', {}, badge('signed in', 'ok'), ' ', h('b', {}, account.email || 'unknown email'), account.plan || account.subscription ? ` (${account.plan || account.subscription})` : '')
      : h('p', {}, badge('not signed in', 'bad'), ' ', account.problem || 'Claude Code is not signed in on this computer.'));
  };
  const load = async () => {
    try { const account = await get('/claude/account'); show(account); return account; }
    catch (e) { clear(status); status.append(h('div', { class: 'banner bad' }, e.message)); return null; }
  };

  const check = h('button', { type: 'button' }, 'Check again');
  check.addEventListener('click', () => busy(check, load));
  const login = h('button', { type: 'button' }, 'Sign in again');
  login.addEventListener('click', () => busy(login, async () => {
    const before = await load();
    let start;
    try { start = await post('/claude/login'); }
    catch (e) { toast(e.message, true); return; }
    if (!start.started) {
      status.append(h('div', { class: 'banner bad' }, start.problem || 'The sign-in window could not be opened.', ' Run ', h('code', {}, start.command), ' in a terminal.'));
      return;
    }
    toast('A console window opened. Sign in there and in the browser it opens.');
    const until = Date.now() + LOGIN_WAIT_MS;
    while (Date.now() < until) {
      await new Promise(resolve => setTimeout(resolve, LOGIN_POLL_MS));
      const now = await load();
      if (now && now.loggedIn && (!before || !before.loggedIn || now.email !== before.email)) { toast(`Signed in as ${now.email}.`); return; }
    }
  }));

  load();
  return h('section', { class: 'card stack' },
    h('div', { class: 'purpose' }, 'The Claude Code account of this computer. Every agent run of every project uses it, so when it hits a usage limit the pool stops. Sign in with another account here; the password is entered only in the browser.'),
    status, h('div', { class: 'row' }, login, check));
}

async function contextEditor(view, key, draft) {
  const card = h('section', { class: 'card stack' },
    h('p', { class: 'muted' }, 'Rules and background the agent reads before every run, such as architecture notes and conventions. The agent can read them but never change them. They are read from the base branch, so commit them there.'));
  view.append(card);
  const files = await get(`${base(key)}/context`);
  const select = h('select', { 'aria-label': 'Context file' }, [h('option', { value: '' }, files.length ? 'Choose a file' : 'No context files yet'), ...files.map(f => h('option', { value: f }, f))]);
  const newPath = h('input', { type: 'text', class: 'mono', placeholder: 'docs/agent-rules.md', 'aria-label': 'New file path' });
  const editor = h('textarea', { class: 'mono', rows: 14, spellcheck: 'false', 'aria-label': 'File text' });
  const save = h('button', { class: 'primary', type: 'button', disabled: true }, 'Save document');
  let current = null;

  select.addEventListener('change', async () => {
    if (!select.value) return;
    await open(select.value);
  });
  async function open(path) {
    try { const f = await get(`${base(key)}/context/file?path=${encodeURIComponent(path)}`); current = path; editor.value = f.text; save.disabled = false; }
    catch (e) { toast(e.message, true); }
  }
  card.append(
    h('div', { class: 'row' }, select, h('span', { class: 'muted' }, 'or a new file'), newPath, h('button', { type: 'button', onclick: async () => {
      if (!newPath.value.trim()) return;
      current = newPath.value.trim(); editor.value = ''; save.disabled = false; editor.focus();
    } }, 'Start a new document')),
    editor, h('div', {}, save));
  save.addEventListener('click', () => busy(save, async () => {
    try { await put(`${base(key)}/context/file`, { path: current, text: editor.value }); toast(`Saved ${current}.`); }
    catch (e) { toast((e.problems || [e.message]).join(' '), true); }
  }));
  if (!draft.context.length) card.append(h('p', { class: 'hint' }, 'To list a file here, first add its path or folder under "Context documents" in the Paths section and save.'));
}
