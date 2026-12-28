import { get } from './api.js';
import { h, emptyState } from './dom.js';
import { patchChildren } from './dompatch.js';
import { pipelineHref } from './pipelinelink.js';
import { summaryLine, lastRunText, updatedText, ageText, countText, shortPath, stateTone, poolNumbers, hasPoolNumbers, needYouText, moreText, needSource } from './overview-model.js';

// The home page (task 1221): one card per project from ONE request (GET /overview). A large card when the pool runs or something
// waits for a person, a small one for the rest; what waits for the whole workspace stands once above them. Start and Resume open
// the Pool page's own run dialog (#/p/<key>/pool/run), so the confirmation and the refusals are the Pool page's. Nothing is
// approved from here. The page reads again every 10 s while the tab is seen and changes the drawn cards in place, so the focus
// and the scroll position stay.

const REFRESH_MS = 10000;
const keyOf = p => encodeURIComponent(p.key);
const pill = (text, tone) => h('span', { class: `ov-pill ${tone || ''}`.trim() }, text);

function progress(card) {
  if (card.percent == null) return [];
  return [
    h('div', { class: 'ov-progress', 'data-part': 'progress' }, h('b', {}, `${card.percent}%`),
      h('div', { class: 'ov-bar', role: 'img', 'aria-label': `${card.percent}% done` }, h('i', { style: `width:${card.percent}%` }))),
    h('div', { class: 'ov-count', 'data-part': 'counts' }, h('span', {}, `${countText(card.closed)} done`), h('span', {}, `${countText(card.left)} left`)),
  ];
}

function numbers(card) {
  return h('div', { class: 'ov-nums', 'data-part': 'pool-numbers' },
    ...poolNumbers(card.pool, card.big).map(n => h('div', { 'data-part': `num-${n.key}` }, h('b', { class: n.hot ? 'hot' : '' }, countText(n.value)), h('span', {}, n.label))));
}

// Only the first Answer of the page is the main button: `first` remembers whether it was given.
function needRow(n, key, first) {
  const main = n.button === 'Answer' && !first.given;
  if (main) first.given = true;
  return h('div', { class: 'ov-need', 'data-part': 'need', 'data-key': `${key}|${n.kind}|${n.id}`, 'data-tone': n.tone },
    h('div', {}, h('a', { class: 'ov-q', href: n.href }, n.title),
      h('div', { class: 'ov-meta' }, pill(n.label, n.tone), ` ${[needSource(n), ageText(n.createdAt)].filter(Boolean).join(', ')}`)),
    h('a', { class: main ? 'bt p ov-btn main' : 'bt ov-btn', 'data-part': 'need-button', href: n.href }, n.button));
}

function needs(card, first) {
  const rest = moreText(card);
  return [
    h('div', { class: 'ov-label', 'data-part': 'needs-label' }, 'Needs you'),
    ...card.needs.map(n => needRow(n, card.key, first)),
    rest ? h('a', { class: 'ov-more', 'data-part': 'more', href: `#/p/${keyOf(card)}/inbox` }, rest) : null,
  ];
}

function slots(card) {
  return card.slots.map(s => h('div', { class: 'ov-slot', 'data-part': 'slot', 'data-key': `slot|${s.id}` },
    h('span', { class: 'n' }, `#${s.id}`), h('span', { class: 't' }, s.title), h('span', { class: 's' }, `${s.step ? `${s.step}, ` : ''}${s.minutes < 1 ? '<1' : s.minutes} min`)));
}

function action(card) {
  if (!card.action) return null;
  return h('a', { class: 'bt ov-btn', 'data-part': 'action', 'data-action': card.action, href: `#/p/${keyOf(card)}/pool/run` }, card.action === 'resume' ? 'Resume' : 'Start');
}

// An error names files by their full path, which makes a phone page wide: the workspace folder is cut there too.
const shortError = (text, workspace) => (workspace ? text.split(workspace).join(shortPath(workspace)) : text);

export function cardView(p, first = { given: false }, workspace = '') {
  const name = h('a', { class: 'ov-name rec', href: `#/p/${keyOf(p)}/pipeline` }, p.name);
  if (p.error) {
    return h('section', { class: 'ov-card', 'data-part': 'card', 'data-project': p.key, 'data-error': 'true' },
      h('div', { class: 'ov-top' }, name), h('div', { class: 'ov-error', 'data-part': 'error', title: p.error }, `This project could not be read: ${shortError(p.error, workspace)}`));
  }
  // A running pool's pill opens the Pipeline filtered to what runs; the Runs link is the quiet way to the run list.
  const state = p.state === 'Running'
    ? h('a', { class: 'ov-hit', href: pipelineHref(p.key, true), 'data-part': 'run-active' }, pill(p.state, stateTone(p.state)))
    : pill(p.state, stateTone(p.state));
  const top = h('div', { class: 'ov-top' }, name, state);
  if (p.needCount) top.append(h('span', { class: 'ov-right' }, h('a', { class: 'ov-hit', href: `#/p/${keyOf(p)}/inbox`, 'data-part': 'need-count' }, pill(needYouText(p.needCount), 'warn'))));
  // Issue 1012: a stored schedule with no job in the scheduler, whether or not a pool runs.
  const missing = () => (p.missingSchedules?.length
    ? h('div', { class: 'ov-error', 'data-part': 'missing-schedules' },
      `Not installed in the system's scheduler: ${p.missingSchedules.join('; ')}. Run: `, h('code', {}, p.reinstallCommand))
    : null);
  const foot = () => h('div', { class: 'ov-foot' }, h('span', { 'data-part': 'last-run' }, lastRunText(p.lastRun)),
    h('span', { class: 'ov-actions' }, h('a', { class: 'ov-more ov-quiet', href: pipelineHref(p.key, false) }, 'Runs'), action(p)));
  if (!p.big) {
    return h('section', { class: 'ov-card', 'data-part': 'card', 'data-project': p.key }, top, ...progress(p),
      hasPoolNumbers(p.pool) ? numbers(p) : null, missing(), foot());
  }
  return h('section', { class: 'ov-card big', 'data-part': 'card', 'data-project': p.key }, top, ...progress(p),
    missing(), ...(p.needs.length ? needs(p, first) : []),
    h('div', { class: 'ov-label', 'data-part': 'pool-label' }, 'Pool', h('span', {}, `updated ${updatedText(p.pool.updatedAt)}`)),
    numbers(p), ...slots(p), foot());
}

function alertsView(alerts, first) {
  if (!alerts?.length) return [];
  return [h('section', { class: 'ov-card ov-alerts', 'data-part': 'alerts', 'data-key': 'alerts' },
    h('div', { class: 'ov-label' }, 'Whole workspace'), ...alerts.map(n => needRow(n, 'workspace', first)))];
}

export async function render({ view, state, go }) {
  const sum = h('p', { class: 'ov-sum', 'data-part': 'summary', 'aria-live': 'polite' });
  const head = h('div', { class: 'ov-head' }, h('h1', {}, 'Overview'), sum,
    h('button', { class: 'bt ov-btn ov-add', type: 'button', onclick: () => go('new') }, 'Add a project'));
  const workspace = h('p', { class: 'ov-workspace', 'data-part': 'workspace', title: state.workspace }, `Workspace: ${shortPath(state.workspace)}`);
  if (!state.projects.length) {
    view.append(h('div', { class: 'ov-page', 'data-page': 'home' }, head,
      h('div', { class: 'card' }, emptyState('Point Autopilot at a git repository. The wizard checks each step before you go on, so nothing is saved half-configured.', { label: 'Add your first project', onclick: () => go('new') }, 'No projects yet')),
      workspace));
    return;
  }
  const alerts = h('div', { 'data-part': 'alerts-place' });
  const grid = h('div', { class: 'ov-grid', 'data-part': 'grid' });
  view.append(h('div', { class: 'ov-page', 'data-page': 'home' }, head, alerts, grid, workspace));
  let stopped = false;
  let data = null;

  // Draws the last answer again, so "updated N s ago" and the ages move on even when nothing else changed.
  function draw() {
    const focused = document.activeElement;
    const first = { given: false };
    const line = summaryLine(data.totals);
    if (sum.textContent !== line) sum.textContent = line;
    patchChildren(alerts, alertsView(data.alerts, first));
    patchChildren(grid, data.projects.map(p => cardView(p, first, state.workspace)));
    // A card that changed its place was moved, which takes the focus away from what is inside it.
    if (focused && focused !== document.body && document.activeElement !== focused && focused.isConnected) focused.focus({ preventScroll: true });
  }

  async function load() {
    const read = await get('/overview');
    if (stopped) return;
    data = read;
    draw();
  }

  const refresh = () => { if (!document.hidden) load().catch(() => { if (!stopped) draw(); /* the next read tries again */ }); };
  await load();
  const timer = setInterval(refresh, REFRESH_MS);
  document.addEventListener('visibilitychange', refresh);
  return () => { stopped = true; clearInterval(timer); document.removeEventListener('visibilitychange', refresh); };
}
