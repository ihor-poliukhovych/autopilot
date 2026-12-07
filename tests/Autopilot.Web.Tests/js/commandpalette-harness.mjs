// Runs the command palette's model in Node. Usage: node commandpalette-harness.mjs <scenario> <jsDir>. Prints one JSON object.
import { pathToFileURL } from 'node:url';
import { join } from 'node:path';

const [, , scenario, jsDir] = process.argv;
const m = await import(pathToFileURL(join(jsDir, 'commandpalettemodel.js')).href);

const projects = [
  { key: 'dev', displayName: 'Autopilot', taskSource: 'local' },
  { key: 'shop-site', displayName: 'Shop', taskSource: 'azure-devops' },
];
const item = (id, title, extra = {}) => ({ id: String(id), title, labels: [], triage: null, lastRun: null, ...extra });
const data = {
  localTasks: true,
  items: [
    item(675, 'Ctrl+K command palette', { labels: ['ui', 'proposal'], lastRun: { branch: 'autopilot/675', message: null }, triage: { label: 'needs-human' } }),
    item(670, 'Group the settings rows by section', { lastRun: { branch: 'autopilot/670', message: 'Opened PR #241' }, triage: { label: 'agent-ready' } }),
    item(672, 'Show the run time on each pool slot'),
    item(67, 'Short number'),
    item(512, 'Keep the login form on a slow network', { labels: ['auth'] }),
    item(455, 'Rate limit for repeated sign-in', { lastRun: { branch: 'fix/login-limit' } }),
  ],
  cards: { 670: { status: { text: 'Merged in PR #241', tone: 'ok', pill: 'Merged' } } },
  poolRunning: { 672: { stage: 'implement' } },
  activeJobs: {},
};
const ids = (rows) => rows.map((r) => r.taskId);
const labels = (rows) => rows.map((r) => r.label);

if (scenario === 'shortcut') {
  const k = await import(pathToFileURL(join(jsDir, 'projectswitchkeys.js')).href);
  console.log(JSON.stringify({
    ctrlK: m.isPaletteShortcut({ key: 'k', ctrlKey: true }),
    metaK: m.isPaletteShortcut({ key: 'K', metaKey: true }),
    altP: m.isPaletteShortcut({ key: 'p', altKey: true }),
    ctrlShiftK: m.isPaletteShortcut({ key: 'K', ctrlKey: true, shiftKey: true }),
    ctrlAltK: m.isPaletteShortcut({ key: 'k', ctrlKey: true, altKey: true }),
    plainK: m.isPaletteShortcut({ key: 'k' }),
    switcherAltP: k.isOpenShortcut({ key: 'p', altKey: true }),
    switcherCtrlK: k.isOpenShortcut({ key: 'k', ctrlKey: true }),
  }));
}

if (scenario === 'match') {
  const q = (text) => m.taskRows(data, text, 'dev');
  console.log(JSON.stringify({
    exact: ids(q('#675')),
    bare: ids(q('675')),
    prefix: ids(q('#67')),
    upper: ids(q('CTRL+K')),
    titleWords: ids(q('settings section')),
    branch: ids(q('fix/login')),
    pr: ids(q('PR #241')),
    prBare: ids(q('pr 241')),
    label: ids(q('auth')),
    labelCase: ids(q('PROPOSAL')),
    login: ids(q('login')),
    none: ids(q('zzzz')),
    empty: ids(q('  ')),
    prefixRows: q('#67').map((r) => [r.taskId, r.rank]),
    marked: q('#67')[1].number.filter((p) => p.mark).map((p) => p.text),
    titleMarked: q('slow')[0].title.filter((p) => p.mark).map((p) => p.text),
    badges: Object.fromEntries(q('#67').map((r) => [r.taskId, r.badge])),
    row675: (({ href, branch, pr, labels }) => ({ href, branch: branch.map((p) => p.text).join(''), pr, labels: labels.map((l) => l.map((p) => p.text).join('')) }))(q('#675')[0]),
    row670pr: q('#670').map((r) => r.pr?.map((p) => p.text).join('')),
  }));
}

if (scenario === 'limit') {
  const many = { items: Array.from({ length: 30 }, (_, i) => item(100 + i, `Same words ${i}`)), cards: {} };
  const rows = m.taskRows(many, 'same words', 'dev');
  console.log(JSON.stringify({ count: rows.length, first: rows[0].taskId, last: rows[7].taskId }));
}

if (scenario === 'groups') {
  const tasks = { status: 'ready', data };
  const base = { key: 'dev', projects, local: true, pool: 'running', tasks };
  const names = (s) => m.buildPalette(s).groups.map((g) => g.id);
  console.log(JSON.stringify({
    emptyQuery: names({ ...base, query: '' }),
    typed: names({ ...base, query: '67' }),
    typedAll: names({ ...base, query: 'o' }),
    pageOnly: names({ ...base, query: 'knowledge' }),
    pages: m.buildPalette({ ...base, query: '' }).groups.find((g) => g.id === 'pages').rows.map((r) => [r.label, r.href]),
    projectsRows: m.buildPalette({ ...base, query: '' }).groups.find((g) => g.id === 'projects').rows.map((r) => [r.label, r.current]),
    projectFilter: m.buildPalette({ ...base, query: 'shop' }).groups.find((g) => g.id === 'projects').rows.map((r) => r.key),
    placeholder: m.buildPalette({ ...base, query: '' }).placeholder,
    loading: m.buildPalette({ ...base, query: 'x', tasks: { status: 'loading' } }).groups.map((g) => [g.id, !!g.loading]),
    loadingEmptyQuery: names({ ...base, query: '', tasks: { status: 'loading' } }),
    error: m.buildPalette({ ...base, query: 'set', tasks: { status: 'error' } }).groups.map((g) => [g.id, !!g.error]),
    pagesStillWorkOnError: m.buildPalette({ ...base, query: 'set', tasks: { status: 'error' } }).rows.map((r) => r.label),
  }));
}

if (scenario === 'actions') {
  const act = (s) => labels(m.actionRows({ pool: 'running', local: true, data, ...s }));
  console.log(JSON.stringify({
    running: act({ query: '' }),
    paused: act({ pool: 'paused', query: '' }),
    stopped: act({ pool: 'stopped', query: '' }),
    unknown: act({ pool: null, query: '' }),
    azure: act({ local: false, query: '' }),
    fill: act({ query: 'login' }),
    fillRow: m.actionRows({ pool: null, local: true, data, query: ' login form ' })[0].title,
    pageName: act({ pool: null, query: 'Tasks' }),
    poolWord: act({ query: 'pool' }),
    pausedPoolWord: act({ pool: 'paused', query: 'pool' }),
    triage: act({ pool: null, query: '#672' }),
    retriage: act({ pool: null, query: '675' }),
    triageMissing: act({ pool: null, query: '#9999' }),
    triageNotLoaded: act({ pool: null, query: '675', data: null }),
    triageAzure: act({ pool: null, local: false, query: '672' }),
    triageRow: m.actionRows({ pool: null, local: true, data, query: '672' }).find((r) => r.action === 'triage').taskId,
  }));
}

if (scenario === 'outside') {
  const s = { key: null, projects, local: true, pool: null, tasks: { status: 'idle' } };
  const empty = m.buildPalette({ ...s, query: '' });
  const typed = m.buildPalette({ ...s, query: '#675' });
  const some = m.buildPalette({ ...s, query: 'sho' });
  console.log(JSON.stringify({
    groups: empty.groups.map((g) => g.id),
    placeholder: empty.placeholder,
    typedGroups: typed.groups.map((g) => g.id),
    typedEmpty: typed.empty,
    typedText: m.emptyText(typed.query),
    some: some.rows.map((r) => r.key),
  }));
}

if (scenario === 'empty') {
  const s = { key: 'dev', projects, local: true, pool: null, tasks: { status: 'ready', data } };
  const r = m.buildPalette({ ...s, query: 'qqqq' });
  const azure = m.buildPalette({ ...s, local: false, query: 'qqqq' });
  console.log(JSON.stringify({
    empty: r.empty, text: m.emptyText(r.query), hint: m.HINT, rows: labels(r.rows), azureEmpty: azure.empty,
    tasksEmpty: m.buildPalette({ ...s, query: '' }).empty,
  }));
}
