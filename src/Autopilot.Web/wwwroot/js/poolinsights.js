// The Insights panel of the Pool page: agent calls, tokens and approximate cost per task, model, role and pool run.
// The numbers come from the steps the pool already stores; cost is what the agents reported, so it is approximate.
import { h } from './dom.js';
import { btn, segmented } from './buttons.js';

/** "$1.23", "<$0.01" or "$0.00". */
export function money(usd) {
  const n = Number(usd) || 0;
  return n > 0 && n < 0.01 ? '<$0.01' : `$${n.toFixed(2)}`;
}

/** "950", "12.3k", "4.5M". */
export function tokens(n) {
  const v = Number(n) || 0;
  if (v < 1000) return String(v);
  return v < 1e6 ? `${(v / 1e3).toFixed(1)}k` : `${(v / 1e6).toFixed(1)}M`;
}

/** The cost cell: the sum, with a star when some calls reported no cost (the panel header explains it). */
export function costText(line) {
  return line.callsWithoutCost ? `${money(line.costUsd)}*` : money(line.costUsd);
}

/** The groups shown, in order: [title, lines, label of a line's key]. Empty groups are left out. */
export function groups(insights) {
  return [
    ['By task', insights.tasks, key => `#${key}`],
    ['By model', insights.models, key => key],
    ['By role', insights.roles, key => key],
    ['By pool run', insights.poolRuns, key => key.slice(0, 8)],
  ].filter(([, lines]) => lines?.length);
}

const table = (title, lines, label) => h('div', { class: 'insights-group', 'data-group': title },
  h('h3', {}, title),
  h('div', { class: 'insights-wrap' }, h('table', { class: 'insights-table' },
    h('thead', {}, h('tr', {}, h('th', {}, ''), h('th', { class: 'num' }, 'Calls'), h('th', { class: 'num' }, 'Tokens'), h('th', { class: 'num' }, 'Cost'))),
    h('tbody', {}, lines.map(l => h('tr', {}, h('td', {}, label(l.key)), h('td', { class: 'num' }, String(l.calls)),
      h('td', { class: 'num' }, tokens(l.tokens)), h('td', { class: 'num' }, costText(l))))))));

export const NOT_AVAILABLE = 'not available';

/** One quality value: "not available" for null, never 0. */
export function qualityValueText(v) {
  if (v?.value === null || v?.value === undefined) return NOT_AVAILABLE;
  const n = Number(v.value);
  const round = x => (Number.isInteger(x) ? String(x) : x.toFixed(1));
  switch (v.unit) {
    case 'usd': return money(n);
    case 'h': return `${round(n)} h`;
    case '%': return `${Math.round(n)}%`;
    default: return v.unit ? `${round(n)} ${v.unit}` : round(n);
  }
}

/** The state of a metric: 'warn', 'ok' or 'na'. */
export const qualityState = m => (!m.available ? 'na' : m.warn ? 'warn' : 'ok');

const qualityCard = m => {
  const state = qualityState(m);
  const values = state === 'na'
    ? [h('span', { class: 'quality-na', 'data-part': 'quality-na' }, NOT_AVAILABLE)]
    : (m.values || []).map(v => h('span', { class: 'quality-value', 'data-value': v.key }, h('span', { class: 'quality-label' }, `${v.label}: `), h('b', {}, qualityValueText(v))));
  const trend = state !== 'na' && m.trend?.length
    ? [h('p', { class: 'quality-trend', 'data-part': 'quality-trend' }, m.trend.map(p => `${p.week}: ${p.count}`).join(' · '))]
    : [];
  return h('div', { class: `quality-metric quality-${state}`, 'data-metric': m.id, 'data-state': state },
    h('h3', {}, m.title, state === 'warn' ? h('span', { class: 'quality-flag', 'data-part': 'quality-warn' }, ' ⚠ Warning') : ''),
    h('div', { class: 'quality-values' }, values),
    ...trend,
    h('p', { class: 'quality-def', 'data-part': 'quality-definition' }, m.definition),
    h('p', { class: 'quality-threshold', 'data-part': 'quality-threshold' }, m.threshold || 'No threshold: trend only.'));
};

/** The speed and quality metrics block; null when the result has none. */
export function qualitySection(quality) {
  if (!quality?.length) return null;
  return h('div', { class: 'insights-quality', 'data-part': 'insights-quality' }, quality.map(qualityCard));
}

const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];

/** "2026-12-07" as "Dec 7". */
export const dayText = week => {
  const [, m, d] = String(week).split('-').map(Number);
  return `${MONTHS[(m || 1) - 1]} ${d}`;
};

/** Hours below 48 as "19 h", longer as "2.4 d". */
export const mergeTimeText = hours => (hours < 48 ? `${Math.round(hours)} h` : `${(hours / 24).toFixed(1)} d`);

const percent = share => `${Math.round(share * 100)}%`;
export const WEEK_CHOICES = [4, 8, 12];

/**
 * The funnel block of the Insights panel (task 1069). `ctx.key` builds the task links; `ctx.load(weeks)` reads the funnel
 * for another number of weeks and the block redraws itself. Null when the result has no funnel.
 */
export function funnelSection(funnel, ctx = {}) {
  if (!funnel) return null;
  const root = h('div', { class: 'insights-funnel', 'data-part': 'insights-funnel', 'aria-labelledby': 'funnel-heading' });
  let data = funnel;
  let weeks = ctx.weeks ?? (funnel.weeks?.length || 4);
  let busy = false;
  let error = null;
  let open = null; // { id, title, ids, opener }
  const buttons = new Map();
  const titleOf = id => data.titles?.[id];

  const na = why => h('span', { class: 'funnel-na', 'data-part': 'funnel-na', 'aria-label': NOT_AVAILABLE, title: why }, '—');
  const close = () => {
    const id = open?.id;
    open = null;
    draw();
    if (id) buttons.get(id)?.focus?.();
  };
  const number = (id, text, ids, title, what) => {
    if (!ids?.length) return h('span', { class: 'funnel-zero' }, text);
    const isOpen = open?.id === id;
    const b = btn({
      label: text, kind: 'text', attrs: { class: 'funnel-num', 'data-cell': id, 'aria-expanded': String(isOpen), 'aria-controls': 'funnel-tasks', 'aria-label': `${what}, ${title}, ${text}: show them` },
      onclick: () => { open = isOpen ? null : { id, title: `${what} · ${title}`, ids }; draw(); buttons.get(id)?.focus?.(); },
    });
    buttons.set(id, b);
    return b;
  };
  const count = (c, id, weekText, what, secondary) => (c ? [number(id, String(c.count), c.taskIds, weekText, what), secondary ? h('span', { class: 'funnel-more' }, secondary) : null] : [na('Not available')]);
  const pair = (median, worst, id, weekText, what, fmt, why) => (median && worst
    ? [number(`${id}-median`, fmt(median.value), median.taskIds, weekText, `${what} median`), h('span', { class: 'funnel-more' }, ' · '), number(`${id}-worst`, fmt(worst.value), worst.taskIds, weekText, `${what} worst`)]
    : [na(why)]);

  const rows = [
    ['triaged', 'Tasks triaged', 'Stored triage records of the week', (w, t) => count(w.triaged, `triaged-${w.week}`, t, 'Tasks triaged')],
    ['ready', 'Agent-ready', 'Share of triaged', (w, t) => (w.agentReadyShare === null || w.agentReadyShare === undefined ? [na('No task was triaged this week')]
      : count(w.agentReady, `ready-${w.week}`, t, 'Agent-ready', `of ${w.triaged.count} · ${percent(w.agentReadyShare)}`))],
    ['first', 'Published on the first run', 'Earliest run of each task', (w, t) => (w.firstRunShare === null || w.firstRunShare === undefined ? [na('No task had its first run this week')]
      : count(w.firstRunsPublished, `first-${w.week}`, t, 'Published on the first run', `of ${w.firstRuns.count} · ${percent(w.firstRunShare)}`))],
    ['runs', 'Agent runs per task', 'Median · worst', (w, t) => pair(w.runsPerTaskMedian, w.runsPerTaskWorst, `runs-${w.week}`, t, 'Agent runs per task', v => String(v), 'No agent call this week')],
    ['gate', 'Gate pass rate', 'Runs that reached the gate', (w, t) => (w.gatePassShare === null || w.gatePassShare === undefined ? [na('No run reached the gate this week')]
      : [number(`gate-${w.week}`, percent(w.gatePassShare), w.gateRuns.taskIds, t, 'Gate pass rate'), h('span', { class: 'funnel-more' }, `${w.gatePassed.count} of ${w.gateRuns.count}`)])],
    ['agree', 'Person agrees with gate', 'Decisions that match the gate', (w, t) => (w.agreeShare === null || w.agreeShare === undefined ? [na('No decision this week')]
      : [number(`agree-${w.week}`, percent(w.agreeShare), w.decided.taskIds, t, 'Person agrees with gate'), h('span', { class: 'funnel-more' }, `${w.agreed.count} of ${w.decided.count}`)])],
    ['merge', 'Agent-ready to merged', 'Median · worst', (w, t) => pair(w.mergeHoursMedian, w.mergeHoursWorst, `merge-${w.week}`, t, 'Agent-ready to merged', mergeTimeText, 'Nothing merged this week')],
  ];

  const weekName = (w, i) => (i === 0 ? 'this week' : `week of ${dayText(w.week)}`);
  const table = () => h('div', { class: 'funnel-wrap', role: 'region', tabindex: '0', 'aria-labelledby': 'funnel-heading' },
    h('table', { class: 'funnel-table' },
      h('thead', {}, h('tr', {}, h('th', { scope: 'col' }, ''), data.weeks.map((w, i) => h('th', { scope: 'col', class: 'num' }, i === 0 ? 'This week' : dayText(w.week))))),
      h('tbody', {}, rows.map(([id, label, sub, cell]) => h('tr', { 'data-row': id },
        h('th', { scope: 'row' }, label, h('small', {}, sub)),
        data.weeks.map((w, i) => h('td', { class: 'num' }, cell(w, weekName(w, i)))))))));

  const taskList = () => {
    if (!open) return null;
    const week = open.title;
    const list = h('div', { class: 'funnel-tasks', id: 'funnel-tasks', 'data-part': 'funnel-tasks', tabindex: '-1' },
      h('h4', {}, `${week} · ${open.ids.length} ${open.ids.length === 1 ? 'task' : 'tasks'}`),
      h('ul', {}, open.ids.map(id => h('li', {}, h('a', { href: `#/p/${ctx.key}/tasks/${id}` }, `#${id}`), titleOf(id) ? h('span', { class: 'funnel-title' }, titleOf(id)) : null))));
    list.addEventListener('keydown', e => { if (e.key === 'Escape') close(); });
    return list;
  };

  const reasons = () => h('div', { class: 'funnel-reasons', 'data-part': 'funnel-reasons' },
    h('h4', {}, `Why a run did not publish · top 10 of the ${weeks} weeks`),
    data.reasons?.length
      ? h('ol', {}, data.reasons.map((r, i) => h('li', {}, h('span', { class: 'funnel-reason-text' }, r.reason),
        number(`reason-${i}`, `${r.count} ${r.count === 1 ? 'run' : 'runs'}`, r.taskIds, `top ${weeks} weeks`, `Reason ${r.reason}`))))
      : h('p', { class: 'funnel-none' }, 'Every run in these weeks published.'));

  const change = async next => {
    if (busy || (next === weeks && !error)) return;
    busy = true;
    draw();
    try {
      data = await ctx.load(next);
      weeks = next;
      error = null;
      open = null;
    } catch (e) {
      error = { weeks: next, message: e?.message || String(e) };
    }
    busy = false;
    draw();
  };

  function draw() {
    buttons.clear();
    const seg = segmented({ items: WEEK_CHOICES.map(n => ({ value: n, label: `${n} weeks`, on: n === weeks })), onPick: v => change(Number(v)), label: 'Weeks shown' });
    for (const b of seg.children ?? seg.kids ?? []) b.disabled = busy;
    root.setAttribute('aria-busy', String(busy));
    root.replaceChildren();
    root.append(h('div', { class: 'funnel-head' }, h('h3', { id: 'funnel-heading' }, 'Funnel by week'),
      h('p', { class: 'funnel-note' }, 'Weeks start on Monday (UTC). Pick a number to see its tasks.'), seg));
    if (error) {
      root.append(h('p', { class: 'funnel-error', role: 'alert' }, `Could not load ${error.weeks} weeks: ${error.message}.`,
        btn({ label: 'Try again', onclick: () => change(error.weeks) })));
    }

    if (!data.hasData) {
      root.append(h('p', { class: 'funnel-empty', 'data-part': 'funnel-empty' }, `No task was triaged or run in this project in the last ${weeks} weeks.`));
      return;
    }

    root.append(table());
    const list = taskList();
    if (list) root.append(list);
    root.append(reasons());
  }

  draw();
  return root;
}

/** The panel for an Insights result from `/projects/<key>/insights`. `ctx` is { key, load(weeks) } for the funnel block. */
export function insightsPanel(insights, ctx = {}) {
  const panel = h('section', { class: 'panel pool-insights', 'data-part': 'pool-insights', 'aria-label': 'Insights' },
    h('div', { class: 'w-head' }, h('h2', {}, 'Insights'), h('span', { class: 'sub' }, 'Approximate: cost is what the agents reported. * Some calls reported none.')));
  const quality = qualitySection(insights?.quality);
  if (quality) panel.append(quality);
  const funnel = funnelSection(insights?.funnel, ctx);
  if (funnel) panel.append(funnel);
  const total = insights?.total;
  if (!total?.calls) {
    panel.append(h('p', { class: 'pool-none', 'data-part': 'insights-empty' }, 'No agent has run in this project yet.'));
    return panel;
  }
  panel.append(h('p', { class: 'insights-total', 'data-part': 'insights-total' },
    h('b', {}, `${total.calls} agent ${total.calls === 1 ? 'call' : 'calls'}`), ` · ${tokens(total.tokens)} tokens · ${costText(total)}`));
  panel.append(h('div', { class: 'insights-groups' }, groups(insights).map(([title, lines, label]) => table(title, lines, label))));
  return panel;
}
