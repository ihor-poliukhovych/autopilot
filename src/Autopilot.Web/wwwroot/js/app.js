import { get, post, ApiError } from './api.js';
import { h, clear, toast, loading, clearLive, liveIndicator, mountLive, hasLive } from './dom.js';
import * as projects from './projects.js';
import * as inbox from './inbox.js';
import * as home from './home.js';
import * as pipeline from './pipeline.js';
import * as tasks from './tasks.js';
import * as pool from './pool.js';
import * as automations from './automations.js';
import * as needs from './needs.js';
import * as knowledge from './knowledge.js';
import * as settings from './settings.js';
import * as wizard from './wizard.js';
import { isOldRuns, runRedirect } from './pipelinelink.js';
import { headerStatus } from './headerstatus.js';
import { themeButton } from './theme.js';
import { headerSwitch, refreshMode } from './settingsautopilot.js';
import { parseRoute, projectPage, withProjectKey } from './routes.js';
import { installScopeGuard } from './projectscope.js';
import { watchBuild } from './build.js';
import { updateBanner } from './update.js';
import { projectSwitch } from './projectswitch.js';
import { commandPalette } from './commandpalette.js';
import { requestNewTask } from './newtaskrequest.js';
import { loadReleases, releaseSelect, releaseUrl } from './release.js';
import { countsRelease, withRelease } from './releasemodel.js';
import { pageTitle } from './projectswitchmodel.js';
import { rememberProject, startRedirect, touchRecent } from './projectswitchkeys.js';
import './feedback.js';
import { pauseBanner } from './pausebanner.js';
import { setupWarning } from './setupwarning.js';
import { markSetupTab } from './projectchecklist.js';
headerSwitch();
// The account pause banner under the header (D-063).
const headerPause = pauseBanner({ host: document.getElementById('pause-host') });
headerPause.start();
updateBanner(document.getElementById('update-host'));

const TABS = [
  ['inbox', 'Inbox', inbox], ['tasks', 'Tasks', tasks], ['pipeline', 'Pipeline', pipeline], ['pool', 'Pool', pool],
  ['automations', 'Automations', automations], ['knowledge', 'Knowledge', knowledge], ['settings', 'Settings', settings],
];
// Old addresses keep working; they sit under the Inbox tab.
const LEGACY = { needs: needs };
// Pages drawn in the shared two-column layout.
const view = document.getElementById('view');
const tabs = document.getElementById('tabs');
let currentKey = null;
const switcher = projectSwitch(document.getElementById('project-switch'), {
  onPick: (key) => go(`p/${encodeURIComponent(key)}/${lastTab}`),
  onAdd: () => go('new'),
  loadCounts: (key) => get(withRelease(`/projects/${encodeURIComponent(key)}/counts`, countsRelease(localStorage, key))),
});
// Ctrl+K (Cmd+K): the command palette (task 675). Alt+P stays the plain project switcher above.
commandPalette({
  api: { get, post },
  context: () => ({ key: currentKey, projects: state.projects }),
  readTasks: key => get(releaseUrl(key, `/projects/${encodeURIComponent(key)}/tasks`)),
  readPool: async key => pipeline.poolStateOf(await get(`/projects/${encodeURIComponent(key)}/pool/status`)),
  navigate: (hash, again) => { if (again && location.hash === hash) dispatchEvent(new HashChangeEvent('hashchange')); else location.hash = hash; },
  pickProject: key => go(`p/${encodeURIComponent(key)}/${lastTab}`),
  requestNewTask,
});
const status = headerStatus({ chip: document.getElementById('status-chip'), readRuns: key => get(`/projects/${encodeURIComponent(key)}/runs`), readPauses: () => get('/pauses'), readState: () => get('/state'), readCounts: key => get(`/projects/${encodeURIComponent(key)}/counts`), liveIndicator, mountLive, hasLive });
let state = { projects: [] };
let cleanup = null;
let lastTab = 'inbox';

// ---- theme ----
// One icon button (task 662): the current theme's icon; a click switches to the other one and the choice is remembered.
themeButton(document.getElementById('theme-toggle'));

// ---- routing ----
function parse() {
  return parseRoute(location.hash);
}

function notFound(address, href, label) {
  return h('div', { class: 'card not-found' },
    h('h1', {}, 'Page not found'),
    h('p', {}, 'There is no page at ', h('code', {}, address), '.'),
    h('p', {}, h('a', { href }, label)));
}

export function go(path) { location.hash = '#/' + path; }

export async function refreshState() {
  state = await get('/state');
  switcher.update(state.projects, currentKey);
  return state;
}

let generation = 0;
let shownPage = '';
// Task 624: answers for an old project never reach a page of the new one (see projectscope.js).
const scope = installScopeGuard(globalThis, () => generation);

// A dialog the old page opened (the run confirmation, a question) belongs to its project: close it as "cancel".
function closeDialog() {
  const dialog = document.getElementById('dialog');
  if (!dialog || !dialog.open) return;
  try { dialog.dispatchEvent(new Event('cancel')); } catch { /* the caller then never hears back */ }
  try { dialog.close(); } catch { /* already closed */ }
}

// A deploy while the page is open: say so, and load the new page files at the next page change (nothing typed is lost).
let build = null;
function newBuild() {
  if (document.getElementById('new-build')) return;
  document.body.prepend(h('div', { id: 'new-build', class: 'banner new-build', role: 'status' }, 'A new version of Autopilot is running. ',
    h('button', { type: 'button', class: 'sm', onclick: () => location.reload() }, 'Reload now')));
}

/** How long after a failed page read it is tried again. */
const RETRY_PAGE_MS = 10000;

async function route() {
  if (build && build.changed()) { location.reload(); return; }
  const mine = ++generation;
  if (cleanup) { try { cleanup(); } catch { /* ignore */ } cleanup = null; }
  clearLive();
  closeDialog();
  const r = parse();
  // The old Decisions tab addresses: the bar gets the Knowledge address, the page below draws that group.
  if (r.name === 'project' && r.redirect) { location.replace(r.redirect); return; }
  scope.enter(r.name === 'project' ? r.key : null);
  // The Runs pages are gone (D-056): a run address opens the run's task in the Pipeline panel.
  if (r.name === 'project' && isOldRuns(r.tab)) {
    const to = await runRedirect(r.key, r.rest, id => get(`/projects/${encodeURIComponent(r.key)}/runs/${encodeURIComponent(id)}`));
    if (mine === generation) location.replace(to);
    return;
  }
  // Each route draws into its own stage; only the newest route may put its stage on the page.
  const stage = h('div');
  const tabBar = h('div', { class: 'tabs-inner', style: 'display:contents' });
  let stop = null;
  // A click must show something at once: put a skeleton in place of the old page while the new one loads.
  view.replaceChildren(loading(), h('div', { class: 'skeleton' }), h('div', { class: 'skeleton' }));
  document.title = 'Autopilot';
  refreshMode();
  try {
    if (r.name === 'project') {
      if (!state.projects.some(p => p.key === r.key)) await refreshState();
      if (!state.projects.some(p => p.key === r.key)) {
        // A renamed project (ADR 0087): the server answers the old key with the project under its new key.
        const renamed = await get(`/projects/${encodeURIComponent(r.key)}`).catch(() => null);
        if (renamed && renamed.key && renamed.key !== r.key) {
          if (mine === generation) location.replace(withProjectKey(location.hash, renamed.key));
          return;
        }
      }
      const project = state.projects.find(p => p.key === r.key);
      if (!project) {
        stage.append(h('div', { class: 'banner bad' }, `There is no project "${r.key}".`));
      } else if (projectPage(r.tab) === 'not-found') {
        renderTabs(tabBar, r, null);
        clear(tabs).append(tabBar);
        document.title = pageTitle('Not found', project.displayName);
        stage.append(notFound(location.hash, `#/p/${encodeURIComponent(r.key)}/inbox`, `Go to the ${project.displayName} Inbox`));
      } else {
        const page = projectPage(r.tab);
        lastTab = page;
        await loadReleases(r.key); // before the page draws: every list asks for the selected release
        const isLegacy = Object.hasOwn(LEGACY, page);
        const screen = isLegacy ? LEGACY[page] : (TABS.find(t => t[0] === page) || TABS[0])[2];
        const current = isLegacy ? 'inbox' : page;
        const settingsTab = renderTabs(tabBar, r, current);
        clear(tabs).append(tabBar);
        document.title = pageTitle(TABS.find(t => t[0] === current)[1], project.displayName);
        // Each page draws its own columns and its own live indicator (the Pool page in its state bar, #574); the shell reserves none.
        stop = await screen.render({
          view: stage, project, key: r.key, rest: r.rest, state, go, refreshState,
          onChecklist: view => markSetupTab(settingsTab, view), // Settings: a skip or a save moves the dot at once
        }) || null;
        // Task 644: a project added without a passing build and test shows its setup warning above the Pool page.
        if (current === 'pool') { const warning = await setupWarning(r.key); if (warning && mine === generation) stage.prepend(warning); }
      }
    } else if (r.name === 'new') {
      document.title = pageTitle('Add a project');
      stop = await wizard.render({ view: stage, mode: 'new', state, go, refreshState }) || null;
    } else if (r.name === 'not-found') {
      document.title = pageTitle('Not found');
      stage.append(notFound(r.path, '#/projects', 'Go to Projects'));
    } else if (r.name === 'needs') {
      document.title = pageTitle('Needs you');
      await refreshState();
      stop = await home.render({ view: stage, state, go }) || null;
    } else {
      document.title = pageTitle('Projects');
      await refreshState();
      stop = await projects.render({ view: stage, state, go }) || null;
    }
  } catch (e) {
    stage.replaceChildren();
    stage.append(h('div', { class: 'banner bad' }, e instanceof ApiError && e.status === 401
      ? 'You are signed out. Run "autopilot ui link" and open the link it prints.'
      : (e.message || 'Something went wrong.')));
    // The server could not be reached or failed (not an answer such as 401 or 404): read the page again by itself.
    if (e instanceof ApiError && (e.status === 0 || e.status >= 500)) setTimeout(() => { if (mine === generation) route(); }, RETRY_PAGE_MS);
  }
  if (mine !== generation) { if (stop) stop(); return; }
  cleanup = stop;
  // The Pool page says the pause in its own state line, with the one Resume and the one Sign in (#858).
  headerPause.setPage(r.name === 'project' ? r.key : null, { hidden: r.name === 'project' && projectPage(r.tab) === 'pool' });
  currentKey = r.name === 'project' ? r.key : null;
  if (currentKey && state.projects.some(p => p.key === currentKey)) { rememberProject(localStorage, currentKey); touchRecent(localStorage, currentKey); }
  switcher.update(state.projects, currentKey);
  status.show(r.name === 'project' && state.projects.some(p => p.key === r.key) ? r.key : null);
  clear(tabs).append(tabBar);
  view.replaceChildren(stage);
  status.ensureLive();
  view.focus({ preventScroll: true });
  // A different tab or project starts at the top; picking an item inside a page keeps the scroll.
  const pageId = r.name === 'project' ? `${r.key}/${lastTab}` : r.name;
  if (pageId !== shownPage) window.scrollTo({ top: 0 });
  shownPage = pageId;
}

/** Draws the tab row and returns the Settings tab, which carries the setup dot. */
function renderTabs(bar, r, current) {
  let settingsTab = null;
  for (const [id, label] of TABS) {
    const link = h('a', { href: `#/p/${encodeURIComponent(r.key)}/${id}` }, label);
    if (id === current) link.setAttribute('aria-current', 'page');
    bar.append(link);
    if (id === 'inbox') {
      get(releaseUrl(r.key, `/projects/${encodeURIComponent(r.key)}/inbox`)).then(items => {
        link.querySelector('.count')?.remove();
        if (items.length) link.append(h('span', { class: 'count' }, String(items.length)));
      }).catch(() => { /* the badge is optional */ });
    }
    // Task 321: the project checklist lives in Settings; its tab says when something there is still open.
    if (id === 'settings') {
      settingsTab = link;
      get(`/projects/${encodeURIComponent(r.key)}/checklist`).then(view => markSetupTab(link, view))
        .catch(() => { /* the dot is optional */ });
    }
  }
  // Task 198: choosing a release only draws the page again; nothing is started or changed.
  const picker = releaseSelect(r.key, () => { route(); });
  if (picker) bar.append(picker);
  return settingsTab;
}

addEventListener('hashchange', route);
try {
  await refreshState();
} catch (e) {
  toast(e.message, true);
}
build = watchBuild(state.build, async () => (await get('/state')).build, newBuild);
addEventListener('visibilitychange', () => { if (!document.hidden && build) build.check(); });
// A bare start (no address) opens the project chosen last time; '#/projects' still shows the home.
{
  const target = startRedirect(location.hash, localStorage, state.projects);
  if (target) location.replace(target);
}
route();
