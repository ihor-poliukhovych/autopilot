// The Insights panel of the Pool page: agent calls, tokens and approximate cost per task, model, role and pool run.
// The numbers come from the steps the pool already stores; cost is what the agents reported, so it is approximate.
import { h } from './dom.js';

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

/** The panel for an Insights result from `/projects/<key>/insights`. */
export function insightsPanel(insights) {
  const panel = h('section', { class: 'panel pool-insights', 'data-part': 'pool-insights', 'aria-label': 'Insights' },
    h('div', { class: 'w-head' }, h('h2', {}, 'Insights'), h('span', { class: 'sub' }, 'Approximate: cost is what the agents reported. * Some calls reported none.')));
  const quality = qualitySection(insights?.quality);
  if (quality) panel.append(quality);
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
