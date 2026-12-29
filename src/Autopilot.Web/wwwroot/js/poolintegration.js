import { h, clear, put, ago, ask, toast } from './dom.js';
import { post } from './api.js';
import { btn } from './buttons.js';

/**
 * The final PR link in the branch row of Settings in effect: a link to it while it is open, null otherwise (#858). Opening the draft is not here:
 * it is the blue step of the "ready for you" state line, or an item of the header's ⋯ menu (openFinalPr).
 */
export function finalPrControl(key, i) {
  if (!i || !i.enabled || !i.branch || !i.finalPrUrl) return null;
  return h('a', { class: 'pool-final-pr', 'data-part': 'final-pr', href: i.finalPrUrl, target: '_blank', rel: 'noopener noreferrer' }, i.draft === false ? 'Final PR ↗' : 'Final PR (draft) ↗');
}

/**
 * The button that opens the final PR of a release branch (task 804): offered when the branch has merges and no PR yet, else null.
 * It stands in the action row under the tiles (task 1257); the link of an open PR is finalPrControl.
 */
export function releaseFinalPrButton(key, i, reload, release) {
  if (!i || !i.enabled || !i.branch || !(i.merges || []).length || i.finalPrUrl) return null;
  return btn({ label: i.draft === false ? 'Open the final PR…' : 'Open the final PR (draft)…', attrs: { class: 'pool-final-pr', 'data-part': 'final-pr' }, onclick: () => openFinalPr(key, i, reload, release) });
}

/** Asks first, then pushes the integration branch and opens the final PR as a draft. True when it opened. */
export async function openFinalPr(key, i, reload, release = null) {
  const ok = await ask({ title: 'Open the final PR?', confirm: i.draft === false ? 'Open the PR' : 'Open as draft', body: [
    h('p', {}, `Pushes ${i.branch} and opens a ${i.draft === false ? '' : 'draft '}PR into ${i.baseBranch} with the gh program.`),
    h('p', { class: 'muted small' }, i.draft === false ? 'You merge it yourself.' : 'It stays a draft. You mark it ready and merge it yourself.')] });
  if (!ok) return false;
  try { const r = await post(`/projects/${encodeURIComponent(key)}/pool/integration/pr${release ? `?release=${encodeURIComponent(release)}` : ''}`); toast(`${r.draft === false ? 'PR' : 'Draft PR'} opened: ${r.url}`); await reload(); return true; } catch (e) { toast(e.message, true); return false; }
}

/** The merged tasks of the integration branch behind a "N merged" disclosure in the Pool header. Null when none. */
export function mergedTasks(i) {
  const merges = (i && i.enabled && i.merges) || [];
  if (!merges.length) return null;
  return h('details', { class: 'pool-merged', 'data-part': 'pool-merged' },
    h('summary', {}, `${merges.length} ${merges.length === 1 ? 'task' : 'tasks'} merged`),
    mergesList(merges));
}

/** How many merged tasks the collapsed Integration branch block shows. */
export const COLLAPSED_COUNT = 5;
export const EXPANDED_KEY = 'autopilot-integration-expanded';

export function readExpanded() {
  try { return localStorage.getItem(EXPANDED_KEY) === 'true'; } catch { return false; }
}

function saveExpanded(value) {
  try { localStorage.setItem(EXPANDED_KEY, value ? 'true' : 'false'); } catch { /* the choice just is not remembered */ }
}

/** Newest merge first. */
export function newestFirst(merges) {
  return [...merges].sort((a, b) => new Date(b.mergedAt) - new Date(a.mergedAt));
}

const dayStart = d => new Date(d.getFullYear(), d.getMonth(), d.getDate());

/** 'Today', 'Yesterday' or a date, in the browser's local time. */
export function dayLabel(when, now = new Date()) {
  const diff = Math.round((dayStart(now) - dayStart(new Date(when))) / 86400000);
  if (diff === 0) return 'Today';
  if (diff === 1) return 'Yesterday';
  return new Date(when).toLocaleDateString(undefined, { year: 'numeric', month: 'short', day: 'numeric' });
}

/** Groups merges (already newest first) by local day: [{ label, merges }]. */
export function groupByDay(merges, now = new Date()) {
  const groups = [];
  for (const m of merges) {
    const label = dayLabel(m.mergedAt, now);
    const last = groups[groups.length - 1];
    if (last && last.label === label) last.merges.push(m); else groups.push({ label, merges: [m] });
  }
  return groups;
}

const mergeRow = m => h('li', { class: 'integration-row' }, `#${m.workItemId} (${m.taskBranch}) `, h('span', { class: 'muted' }, ago(m.mergedAt)));

/** The merged-task list: 5 newest when collapsed, every merge grouped by day when expanded. */
export function mergesList(merges, now = new Date()) {
  const holder = h('div', { class: 'integration-merges', 'data-part': 'integration-merges' });
  if (!merges.length) return holder;
  const sorted = newestFirst(merges);
  let expanded = readExpanded() && sorted.length > COLLAPSED_COUNT;
  const draw = () => {
    put(clear(holder),
      h('p', { class: 'muted small', 'data-part': 'integration-count' }, `${sorted.length} ${sorted.length === 1 ? 'task' : 'tasks'} merged`),
      expanded
        ? h('div', {}, groupByDay(sorted, now).map(g => h('div', { class: 'integration-day' },
            h('h3', { class: 'integration-day-heading' }, g.label),
            h('ul', { class: 'integration-list' }, g.merges.map(mergeRow)))))
        : h('ul', { class: 'integration-list' }, sorted.slice(0, COLLAPSED_COUNT).map(mergeRow)),
      sorted.length > COLLAPSED_COUNT
        ? h('button', { type: 'button', class: 'link', 'data-part': 'integration-toggle', onclick: () => { expanded = !expanded; saveExpanded(expanded); draw(); } },
            expanded ? 'Show fewer' : `Show all ${sorted.length}`)
        : null);
  };
  draw();
  return holder;
}
