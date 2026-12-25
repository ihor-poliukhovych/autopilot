import { get } from './api.js';
import { h, clear, emptyState } from './dom.js';
import { waited } from './inbox.js';
import { pipelineHref } from './pipelinelink.js';
import { summaryLine, lastRunText, updatedText, stateTone, poolNumbers, hasPoolNumbers, moreText } from './overview-model.js';

// The home page (task 1221): one card per project from ONE request (GET /overview). A large card when the pool runs or something
// waits for a person, a small one for the rest. Start and Resume open the Pool page's own run dialog (#/p/<key>/pool/run), so the
// confirmation and the refusals are the Pool page's. Nothing is approved from here. The page reads again every 10 s and draws
// again only when the answer changed, so the focus and the scroll position stay.

const REFRESH_MS = 10000;
const keyOf = p => encodeURIComponent(p.key);
const pill = (text, tone) => h('span', { class: `ov-pill ${tone || ''}`.trim() }, text);

function progress(card) {
  if (card.percent == null) return [];
  return [
    h('div', { class: 'ov-progress', 'data-part': 'progress' }, h('b', {}, `${card.percent}%`),
      h('div', { class: 'ov-bar', role: 'img', 'aria-label': `${card.percent}% done` }, h('i', { style: `width:${card.percent}%` }))),
    h('div', { class: 'ov-count', 'data-part': 'counts' }, h('span', {}, `${card.closed} done`), h('span', {}, `${card.left} left`)),
  ];
}

function numbers(card) {
  return h('div', { class: 'ov-nums', 'data-part': 'pool-numbers' },
    ...poolNumbers(card.pool).map(n => h('div', { 'data-part': `num-${n.key}` }, h('b', { class: n.hot ? 'hot' : '' }, String(n.value)), h('span', {}, n.label))));
}

function needs(card) {
  const rest = moreText(card);
  return [
    h('div', { class: 'ov-label' }, 'Needs you'),
    ...card.needs.map(n => h('div', { class: 'ov-need', 'data-part': 'need', 'data-tone': n.tone },
      h('div', {}, h('a', { class: 'q', href: n.href }, n.title),
        h('div', { class: 'ov-meta' }, pill(n.label, n.tone), ` #${n.id}, ${waited(n.createdAt)}`)),
      h('a', { class: 'ov-btn', href: n.href }, n.button))),
    rest ? h('a', { class: 'ov-more', 'data-part': 'more', href: `#/p/${keyOf(card)}/inbox` }, rest) : null,
  ];
}

function slots(card) {
  return card.slots.map(s => h('div', { class: 'ov-slot', 'data-part': 'slot' },
    h('span', {}, `#${s.id}`), h('span', { class: 't' }, s.title), h('span', { class: 's' }, `${s.step ? `${s.step}, ` : ''}${s.minutes < 1 ? '<1' : s.minutes} min`)));
}

function action(card) {
  if (!card.action) return null;
  return h('a', { class: 'ov-btn main', 'data-part': 'action', 'data-action': card.action, href: `#/p/${keyOf(card)}/pool/run` }, card.action === 'resume' ? 'Resume' : 'Start');
}

export function cardView(p) {
  const name = h('a', { class: 'ov-name', href: `#/p/${keyOf(p)}/pipeline` }, p.name);
  if (p.error) {
    return h('section', { class: 'ov-card', 'data-part': 'card', 'data-project': p.key, 'data-error': 'true' },
      h('div', { class: 'ov-top' }, name), h('div', { class: 'ov-error', 'data-part': 'error' }, `This project could not be read: ${p.error}`));
  }
  // A running pool's pill opens the Pipeline filtered to what runs; the Runs link is the quiet way to the run list.
  const state = p.state === 'Running'
    ? h('a', { class: `ov-pill ${stateTone(p.state)}`, href: pipelineHref(p.key, true), 'data-part': 'run-active' }, p.state)
    : pill(p.state, stateTone(p.state));
  const top = h('div', { class: 'ov-top' }, name, state);
  if (p.needCount) top.append(h('span', { class: 'ov-right' }, h('a', { href: `#/p/${keyOf(p)}/inbox`, 'data-part': 'need-count' }, pill(`${p.needCount} need you`, 'warn'))));
  const foot = () => h('div', { class: 'ov-foot' }, h('span', { 'data-part': 'last-run' }, lastRunText(p.lastRun)),
    h('a', { class: 'ov-more', href: pipelineHref(p.key, false) }, 'Runs'), action(p));
  if (!p.big) {
    return h('section', { class: 'ov-card small', 'data-part': 'card', 'data-project': p.key }, top, ...progress(p),
      hasPoolNumbers(p.pool) ? numbers(p) : null, foot());
  }
  return h('section', { class: 'ov-card big', 'data-part': 'card', 'data-project': p.key }, top, ...progress(p),
    ...(p.needs.length ? needs(p) : []),
    h('div', { class: 'ov-label' }, 'Pool', h('span', {}, `updated ${updatedText(p.pool.updatedAt)}`)),
    numbers(p), ...slots(p), foot());
}

export async function render({ view, state, go }) {
  view.append(h('div', { class: 'page-head' },
    h('div', {}, h('h1', {}, 'Projects'), h('p', {}, `Workspace: ${state.workspace}`)),
    h('div', { class: 'row' }, h('button', { class: 'primary', type: 'button', onclick: () => go('new') }, 'Add a project'))));
  if (!state.projects.length) {
    view.append(h('div', { class: 'card' }, emptyState('Point Autopilot at a git repository. The wizard checks each step before you go on, so nothing is saved half-configured.', { label: 'Add your first project', onclick: () => go('new') }, 'No projects yet')));
    return;
  }
  const sum = h('p', { class: 'ov-sum', 'data-part': 'summary', 'aria-live': 'polite' });
  const grid = h('div', { class: 'ov-grid', 'data-part': 'grid' });
  const page = h('div', { class: 'ov-page', 'data-page': 'home' }, sum, grid);
  view.append(page);
  let stopped = false;
  let drawn = null;

  async function load() {
    const data = await get('/overview');
    if (stopped) return;
    // The pool numbers carry the time they were read, so the signature leaves it out: a read that changed nothing draws nothing.
    const signature = JSON.stringify(data, (k, v) => (k === 'updatedAt' ? undefined : v));
    if (signature === drawn) return;
    drawn = signature;
    sum.textContent = summaryLine(data.totals);
    clear(grid);
    grid.append(...data.projects.map(cardView));
  }

  await load();
  const timer = setInterval(() => { if (!document.hidden) load().catch(() => { /* the next read tries again */ }); }, REFRESH_MS);
  return () => { stopped = true; clearInterval(timer); };
}
