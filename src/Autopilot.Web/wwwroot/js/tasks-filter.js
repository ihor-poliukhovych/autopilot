import { stepsOf, lastOf } from './tasks-table.js';
import { stepName as stepNameOf, stepNames, currentName } from './stepnames.js';
import { isUngrouped } from './tree.js';

/**
 * The filters of the Tasks page (#572), applied in the page to the list it already loaded (every open task and the
 * tree), so a chip or a search sends no request. Groups are kept when a task inside them matches.
 * A filter is { state: [], triage: [], step: [], label: [], parent: [], q: '', pool: false }; an empty list means "all",
 * and `pool` keeps only the tasks in the pool queue (the "In the pool" tab of the triage filter, #860).
 */
export const TRIAGE = [['needs-human', 'Needs you'], ['agent-ready', 'Ready'], ['not-triaged', 'Not triaged'], ['stale', 'Triaged under older rules']];
export const NO_GROUP = 'none';
const DEPENDS = /^depends-on[:-](\S+)$/i;

export const emptyFilter = () => ({ state: [], triage: [], step: [], label: [], parent: [], q: '', pool: false });
/** The page opens on the open tasks (the design's STATE Open chip); Clear goes back to this. */
export const defaultFilter = () => ({ ...emptyFilter(), state: ['open'] });
export const isFiltered = f => !!(f.q || f.pool || f.state.length || f.triage.length || f.step.length || f.label.length || f.parent.length);
/** True when the filter differs from the default, so Clear has something to clear. */
export const isChanged = f => JSON.stringify({ ...f, q: f.q || '', pool: !!f.pool }) !== JSON.stringify(defaultFilter());

/** The labels shown as chips (a depends-on label is shown as "Depends on" instead) and the tasks it depends on. */
export const plainLabels = labels => (labels || []).filter(l => !DEPENDS.test(l));
export const dependsOn = labels => (labels || []).map(l => DEPENDS.exec(l)).filter(Boolean).map(m => m[1]);

/** The triage values of a task: its label, plus "stale" when its text changed since triage. Same rules as TaskQuery. */
export function triageKeys(item) {
  const t = item && item.triage;
  if (!t) return ['not-triaged'];
  const keys = [t.label === 'agent-ready' ? 'agent-ready' : 'needs-human'];
  if (t.stale) keys.push('stale');
  return keys;
}

/** The step a task is at, by name: the current (or failed) dot of its card, "Done", or "Not started". */
export function stepName(entry, cards = {}, jobs = {}) {
  const doneName = (((cards[entry.id] || {}).dots || []).find(d => d.id === 'done') || {}).step || stepNameOf('done');
  if (entry.node && entry.node.closed) return doneName;
  const s = stepsOf(cards[entry.id], jobs[entry.id]);
  if (s.stage === doneName || s.stage === 'Not started') return s.stage;
  return s.stage.split(' · ')[0];
}

/**
 * Every task of the page once: the tree's task nodes with their group, then list items the tree lacks. A group's own
 * list item is marked `group`, so only the search finds it (D-083), never a chip.
 */
export function taskEntries(tree, items) {
  const byId = Object.fromEntries((items || []).map(i => [String(i.id), i]));
  const out = [];
  const seen = new Set();
  const groups = new Set();
  const walk = (nodes, parent) => {
    for (const n of nodes || []) {
      if (isUngrouped(n)) { walk(n.children, NO_GROUP); continue; } // not a task and not a group of the filters
      if (n.counts) { groups.add(String(n.id)); walk(n.children, String(n.id)); continue; }
      const id = String(n.id);
      seen.add(id);
      out.push({ id, node: n, item: byId[id] || null, parent });
      walk(n.children, id);
    }
  };
  walk(tree, NO_GROUP);
  for (const item of items || []) {
    const id = String(item.id);
    if (!seen.has(id)) out.push({ id, node: null, item, parent: NO_GROUP, group: groups.has(id) });
  }
  return out;
}

/** True when the search (#id, or words in the title) finds the entry; an empty search finds everything. */
function found(entry, f) {
  const q = (f.q || '').trim();
  if (!q) return true;
  const title = (entry.node || entry.item).title || '';
  return title.toLowerCase().includes(q.toLowerCase()) || entry.id === q.replace(/^#/, '');
}

/**
 * The ids the table keeps: the tasks that pass every chip and the search, and a group only when the search names it
 * (then it shows with all its tasks). A chip such as STATE Open never keeps a whole group, or its closed tasks would show.
 */
export function keptIds(entries, f, cards, jobs) {
  return new Set(entries.filter(e => (e.group ? !!(f.q || '').trim() && found(e, f) : matches(e, f, cards, jobs))).map(e => e.id));
}

/** True when a task passes every chip and the search (#id, or words in the title). */
export function matches(entry, f, cards, jobs) {
  const any = (list, values) => !list.length || values.some(v => list.includes(v));
  const closed = !!(entry.node && entry.node.closed);
  if (!any(f.state, [closed ? 'closed' : 'open'])) return false;
  if (!any(f.triage, entry.item ? triageKeys(entry.item) : [])) return false;
  // A saved filter that holds an old step name (Qualify, Implement...) selects the step it is now.
  if (!any(f.step.map(currentName), [stepName(entry, cards, jobs)])) return false;
  if (!any(f.label, plainLabels(entry.item && entry.item.labels))) return false;
  if (!any(f.parent, [entry.parent])) return false;
  if (f.pool && !(entry.item && entry.item.inPool)) return false;
  return found(entry, f);
}

/** The options of each chip with how many tasks have each value. */
export function chipOptions(entries, groups, cards, jobs) {
  const count = (values) => { const m = new Map(); for (const v of values) m.set(v, (m.get(v) || 0) + 1); return m; };
  const states = count(entries.map(e => (e.node && e.node.closed ? 'closed' : 'open')));
  const triage = count(entries.flatMap(e => (e.item ? triageKeys(e.item) : [])));
  const steps = count(entries.map(e => stepName(e, cards, jobs)));
  const labels = count(entries.flatMap(e => plainLabels(e.item && e.item.labels)));
  const parents = count(entries.map(e => e.parent));
  // The order is the server's: Not started first, then the steps as the cards' dots (the Core registry) list them.
  const ORDER = ['Not started', ...stepNames(cards)];
  const rank = s => { const i = ORDER.indexOf(s); return i < 0 ? 50 : i; };
  return {
    state: [['open', 'Open'], ['closed', 'Closed']].map(([value, text]) => ({ value, text, count: states.get(value) || 0 })),
    triage: TRIAGE.map(([value, text]) => ({ value, text, count: triage.get(value) || 0 })),
    step: [...steps.keys()].sort((a, b) => rank(a) - rank(b) || a.localeCompare(b)).map(s => ({ value: s, text: s, count: steps.get(s) })),
    label: [...labels.keys()].sort((a, b) => a.localeCompare(b)).map(l => ({ value: l, text: l, count: labels.get(l) })),
    parent: [{ value: NO_GROUP, text: 'No group', count: parents.get(NO_GROUP) || 0 },
      ...groups.map(g => ({ value: String(g.id), text: `#${g.id} ${g.title}`, count: parents.get(String(g.id)) || 0 }))],
  };
}

/** The tree with only the matching tasks, the groups that hold one, and a matching group with all its tasks. */
export function pruneTree(nodes, keep) {
  const out = [];
  for (const n of nodes || []) {
    // A group found by itself (its number or title) shows with all its tasks; otherwise only the branches holding a match.
    if (n.counts && keep.has(String(n.id))) { out.push(n); continue; }
    const children = pruneTree(n.children, keep);
    if (n.counts ? children.length : (keep.has(String(n.id)) || children.length)) out.push({ ...n, children });
  }
  return out;
}

const TRIAGE_RANK = { 'needs-human': 0, 'not-triaged': 1, 'agent-ready': 2 };
/** Sort keys of the table columns; null leaves the server's order. */
export function sortKey(key, id, item, card, job) {
  if (key === 'task') return Number(id) || 0;
  if (key === 'triage') return TRIAGE_RANK[triageKeys(item)[0]] ?? 3;
  if (key === 'steps') { const s = stepsOf(card, job); const i = s.dots.findIndex(d => d.cls && d.cls !== 'ok'); return s.stage === 'Done' ? 99 : i < 0 ? -1 : i; }
  if (key === 'updated') { const at = lastOf(item); return at ? new Date(at).getTime() : 0; }
  return 0;
}

/** Sorts tree siblings (and a flat list) by a column; groups stay above loose tasks only when no sort is chosen. */
export function sortNodes(nodes, sort, byId, cards, jobs) {
  if (!sort || !sort.key) return nodes;
  const dir = sort.dir === 'desc' ? -1 : 1;
  const key = n => sortKey(sort.key, String(n.id), byId[String(n.id)], cards[String(n.id)], jobs[String(n.id)]);
  return [...nodes].map(n => (n.children && n.children.length ? { ...n, children: sortNodes(n.children, sort, byId, cards, jobs) } : n))
    // Ungrouped stays the last row whatever the column and direction.
    .sort((a, b) => (isUngrouped(a) - isUngrouped(b)) || (key(a) - key(b)) * dir || (Number(a.id) - Number(b.id)));
}
