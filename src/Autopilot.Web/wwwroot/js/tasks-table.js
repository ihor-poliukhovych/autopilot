import { h, clear } from './dom.js';
import { canMoveTo } from './tree.js';
import { sortHeader } from './ui.js';
import { stepStripEl, legendEl, ringOf, treeTaskRow, chevronEl, needChipEl, progressEl } from './task-row.js';

/**
 * The Tasks page list as one table (task 436): columns Task, Triage, Autopilot steps, Labels and Last.
 * Groups are rows with a chevron, a task count and a progress bar; their tasks sit indented under them.
 * With a task open the same rows show as a narrow list beside the shared panel (CSS hides the wide columns).
 */

export const COLUMNS = ['Task', 'Triage', 'Autopilot steps', 'Labels', 'Updated'];
const SORT_KEYS = ['task', 'triage', 'steps', null, 'updated'];

const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
const pad2 = n => String(n).padStart(2, '0');
/** "13:02" for today, "27 Nov" for an earlier day (the Updated column). */
export function shortWhen(iso, now = new Date()) {
  if (!iso) return '';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return '';
  return d.toDateString() === now.toDateString() ? `${pad2(d.getHours())}:${pad2(d.getMinutes())}` : `${d.getDate()} ${MONTHS[d.getMonth()]}`;
}
/** "28 Nov 12:18" (the Task tab's dates). */
export function dayTime(iso) {
  if (!iso) return '';
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? '' : `${d.getDate()} ${MONTHS[d.getMonth()]} ${pad2(d.getHours())}:${pad2(d.getMinutes())}`;
}

/** Triage of a list item as the pill text and its class: agent-ready green, needs a person amber, not triaged grey. */
export function triagePill(item) {
  const t = item && item.triage;
  if (!t) return { text: 'Not triaged', cls: 'none' };
  return t.label === 'agent-ready' ? { text: 'Agent-ready', cls: 'ready' } : { text: 'Needs a person', cls: 'human' };
}

/**
 * The step dots of a row and the line under them, from the pipeline card of the task.
 * The current step is amber when a person is due, pulsing accent while an agent works on it, an accent ring while it waits
 * for its turn, red when it failed.
 */
export function stepsOf(card, job) {
  const dots = (card && card.dots) || [];
  const cur = dots.find(d => d.state === 'problem') || dots.find(d => d.state === 'paused') || dots.find(d => d.state === 'current');
  const tone = !cur ? 'idle'
    : cur.state === 'problem' ? 'bad'
      : job ? 'now'
      : cur.state === 'paused' ? 'hold'
        : card.actionDue ? 'wait'
          : cur.step === 'Start' ? 'idle' : 'cur';
  const cls = d => d.state === 'done' ? 'ok' : (d === cur ? tone : '');
  let stage = 'Not started';
  if (job) stage = `${cur ? cur.step : 'Implement'} · ${job.step || job.status || 'running'}`;
  else if (cur && cur.step !== 'Start') stage = card.actionLabel ? `${cur.step} · ${card.actionLabel}` : cur.step;
  else if (dots.length && dots.every(d => d.state === 'done')) stage = 'Done';
  return { dots: dots.map(d => ({ step: d.step, state: d.state, cls: cls(d) })), stage, tone: stage === 'Done' ? 'ok' : tone };
}

/** When the task last moved: its last run, else its triage. */
export function lastOf(item) {
  const r = item && item.lastRun;
  return (r && (r.finishedAt || r.startedAt)) || (item && item.triage && item.triage.triagedAt) || null;
}

export const labelClass = l => /^P1$/i.test(l) ? 'p1' : /^P2$/i.test(l) ? 'p2' : '';
const DEPENDS = /^depends-on[:-]/i;

/** Second line of a task row: the pool place, its parked mark and what it waits for. */
function metaOf(item, node) {
  const parts = [];
  if (item && item.assignedTo) parts.push(item.assignedTo);
  if (item && item.inPool) parts.push(`queue #${item.poolPosition}`);
  if (node && node.parked) parts.push('parked');
  if (node && node.dependsOn && node.dependsOn.length) parts.push(`depends on ${node.dependsOn.map(d => `#${d}`).join(', ')}`);
  return parts.join(' · ');
}

/**
 * The Triage cell of a row as three things (#639): one status chip, one grey reason sentence and one action.
 * `action` is 'run' (never triaged), 'again' (triage failed or the verdict is out of date) or null. No new data:
 * it reads the triage of the item and the last triage job.
 */
export function triageCellView(item, job) {
  const pill = triagePill(item);
  const t = item && item.triage;
  const stale = !!(t && t.stale);
  const failed = !!(job && !job.isActive && job.status === 'failed');
  const running = !!(job && job.isActive);
  const closed = !!(item && item.closed);
  let chip = pill.text;
  let cls = pill.cls;
  let reason = '';
  let action = null;
  if (running) reason = 'Triage is running.';
  else if (stale && failed) { chip = 'Stale triage'; cls = 'human'; reason = 'Triage failed; the earlier verdict is out of date.'; action = 'again'; }
  else if (stale) { chip = 'Stale triage'; cls = 'human'; reason = t.rulesChanged ? 'The triage rules changed; the earlier verdict is out of date.' : 'The text changed; the earlier verdict is out of date.'; action = 'again'; }
  else if (failed) { reason = t ? 'Triage failed; the earlier verdict still stands.' : 'Triage failed; the task is not triaged yet.'; action = t ? 'again' : 'run'; }
  else if (!t) action = 'run';
  if (closed || running) action = null;
  return { chip, cls, reason, action, title: failed && job.message ? job.message : null };
}

/**
 * Draws the table into `box`. Rows are { node, item, depth } where node is a tree node (or null in a filtered list)
 * and item the list item. `opts`: onTriage(button, id) (Run triage on a not triaged task), cards, jobs, selectedId, expanded, onSelect(id), onMove(id, parentId), check(node), nodes.
 */
export function renderTable(box, rows, opts) {
  clear(box);
  const { narrow = false, cards = {}, jobs = {}, triageJobs = {}, expanded, onSelect, onMove, onTriage, check, nodes = [], sort, onSort } = opts;
  // The shared sortable header (D-050); its first cell is the lead column of the rows.
  const head = sortHeader({
    columns: [{ key: 'lead', text: '', sortable: false, cls: 'tt-lead' },
      ...COLUMNS.map((text, i) => ({ key: SORT_KEYS[i] || `c${i}`, text, sortable: !!(SORT_KEYS[i] && onSort), align: i === 4 ? 'end' : null, cls: `tt-col tt-c${i}` }))],
    sort: sort || { key: null, dir: 'asc' }, onSort,
  });
  head.classList.add('tt-row');
  head.classList.add('tt-head');
  if (onMove) head.title = 'Drop a task here to take it out of its group';
  if (onMove) {
    // The header row is the top level: a task dropped on it leaves its group.
    head.addEventListener('dragover', ev => { ev.preventDefault(); head.classList.add('drop'); });
    head.addEventListener('dragleave', () => head.classList.remove('drop'));
    head.addEventListener('drop', ev => {
      ev.preventDefault(); head.classList.remove('drop');
      const moved = ev.dataTransfer?.getData('text/plain');
      if (moved) onMove(moved, null);
    });
  }
  box.append(head);
  // The numbered circles of the compact list say what each number is, once above the rows.
  // The wide table carries the same legend for a phone width, where its rows show the circles (CSS shows it there only).
  const firstCard = Object.values(cards).find(c => c && c.dots && c.dots.length);
  box.append(legendEl(firstCard ? firstCard.dots.map(d => d.step) : [], !narrow));

  // A row is dragged onto a group row to move into it.
  const wireDrag = (row, id, node) => {
    row.addEventListener('dragstart', ev => { ev.dataTransfer?.setData('text/plain', id); row.classList.add('dragging'); });
    row.addEventListener('dragend', () => row.classList.remove('dragging'));
    if (node) {
      row.addEventListener('dragover', ev => { ev.preventDefault(); row.classList.add('drop'); });
      row.addEventListener('dragleave', () => row.classList.remove('drop'));
      row.addEventListener('drop', ev => {
        ev.preventDefault(); row.classList.remove('drop');
        const moved = ev.dataTransfer?.getData('text/plain');
        if (moved && moved !== id && canMoveTo(nodes, moved, node.id)) onMove(moved, node.id);
      });
    }
  };

  for (const { node, item, depth } of rows) {
    const id = String(node ? node.id : item.id);
    const isGroup = !!(node && node.counts);
    const open = isGroup && expanded ? expanded.get(node.id) : true;
    const title = node ? node.title : item.title;
    const onclick = () => onSelect(id);
    const onkeydown = ev => { if (ev.key === 'Enter' || ev.key === ' ') { ev.preventDefault(); onSelect(id); } };
    let row;
    // The group pieces (chevron, open count, needs-you chip) are the same in both layouts.
    const gc = isGroup ? node.counts : null;
    const group = isGroup ? { open, done: gc.done, total: gc.done + gc.inProgress + gc.needsYou + gc.notStarted, needsYou: gc.needsYou, onToggle: () => { expanded.set(node.id, !open); opts.onRepaint?.(); } } : null;
    if (narrow) {
      // The narrow list beside the panel: the shared one-line tree row with the status ring (task 586).
      row = treeTaskRow({
        id, title, depth, onclick, onkeydown, closed: !!(node && node.closed),
        group,
        ring: isGroup || (!item && node) ? null : ringOf(cards[id], jobs[id]),
        attrs: { draggable: onMove ? 'true' : null },
      });
      if (onMove) wireDrag(row, id, isGroup ? node : null);
      box.append(row);
      continue;
    }
    row = h('div', {
      class: `tt-row tt-item${isGroup ? ' tt-group' : ''}${depth ? ' tt-kid' : ''}${node && node.closed ? ' tt-closed' : ''}`,
      role: 'row', tabindex: '0', 'data-id': id, draggable: onMove ? 'true' : null,
      style: depth ? `--depth:${depth}` : null, onclick, onkeydown,
    });

    const lead = h('span', { class: 'tt-lead' }, check ? h('label', { class: 'tt-hit', onclick: ev => ev.stopPropagation() }, check(node || item)) : null,
      isGroup ? chevronEl(id, group) : null);

    let metaLine;
    if (isGroup) {
      const c = node.counts;
      const total = c.done + c.inProgress + c.needsYou + c.notStarted;
      metaLine = h('div', { class: 'tt-meta' }, h('span', {}, `${node.kind || 'group'} · ${total} ${total === 1 ? 'task' : 'tasks'}`),
        h('span', { class: 'tt-prog', role: 'progressbar', 'aria-valuemin': '0', 'aria-valuemax': String(total), 'aria-valuenow': String(c.done) },
          h('s', {}, h('span', { style: `width:${total ? Math.round(100 * c.done / total) : 0}%` })), `${c.done} of ${total} done`));
    } else {
      const meta = metaOf(item, node);
      metaLine = meta ? h('div', { class: 'tt-meta' }, meta) : null;
    }

    const view = item && !isGroup ? triageCellView(item, triageJobs[id]) : null;
    // A group, or a closed task (the tree has it, the list of open items does not), shows its tree status instead of dots.
    // A group's "needs you" is the red chip next to its title, so the stage text is left out for it.
    // A group row stays short (bar and "n of m done"): never "not started" next to a bar that already has done tasks.
    const status = n => h('div', { class: 'tt-steps' }, n.counts && (n.status === 'needs you' || (n.status === 'not started' && (n.counts.done > 0 || anyRun(n, cards)))) ? null
      : h('div', { class: `tt-stage ${n.status === 'needs you' ? 'wait' : n.status === 'done' ? 'ok' : 'idle'}`, 'data-part': 'stage' }, n.closed && !n.counts ? 'Done · closed' : n.status));
    // A task shows the shared status ring in place of the step dots (task 586); no step-dot line is drawn.
    const steps = isGroup || (!item && node) ? status(node) : h('div', { class: 'tt-steps' }, stepStripEl(cards[id], jobs[id]));
    const labels = ((item && item.labels) || []).filter(l => !DEPENDS.test(l));
    const when = isGroup ? null : lastOf(item);

    row.append(lead,
      h('div', { class: 'tt-col tt-c0 tt-task' },
        h('div', { class: 'tt-title' }, h('span', { class: 'tt-id' }, `#${id}`), h('span', { class: 'tt-ttl', title }, title), needChipEl(group), metaLine)),
      h('div', { class: 'tt-col tt-c1' }, view ? [
        h('span', { class: `tt-tri ${view.cls}`, 'data-part': 'tri-chip' }, h('i', { 'aria-hidden': 'true' }), view.chip),
        view.reason ? h('span', { class: 'tt-reason', 'data-part': 'tri-reason', title: view.title }, view.reason) : null,
        // Never triaged offers Run triage, a failed or out-of-date verdict offers Triage again: the existing triage call (task 597, 639).
        onTriage && view.action
          ? h('button', { type: 'button', class: `${view.action === 'run' ? 'primary ' : ''}sm tt-run-triage`, 'data-action': view.action === 'run' ? 'run-triage' : 'triage-again', onclick: ev => { ev.stopPropagation(); onTriage(ev.currentTarget, id); } }, view.action === 'run' ? 'Run triage' : 'Triage again') : null,
      ] : null),
      h('div', { class: 'tt-col tt-c2' }, steps),
      h('div', { class: 'tt-col tt-c3 tt-labels' }, labels.map(l => h('span', { class: `tt-label ${labelClass(l)}` }, l))),
      h('div', { class: 'tt-col tt-c4 tt-last', title: when || null }, shortWhen(when)));

    if (onMove) wireDrag(row, id, isGroup ? node : null);
    box.append(row);
  }
}

/** True when a task under the group has a run behind it (a card step past Start), so the group is never "not started". */
function anyRun(node, cards) {
  return (node.children || []).some(c => c.counts ? anyRun(c, cards) : ((cards[c.id] && cards[c.id].dots) || []).some(d => d.step !== 'Start' && d.state !== 'pending'));
}

/** Tree nodes to table rows in display order; the tasks of a collapsed group are left out. */
export function treeRows(nodes, byId, expanded, depth = 0, out = []) {
  for (const n of nodes) {
    out.push({ node: n, item: byId[String(n.id)] || null, depth });
    if (n.counts && (!expanded || expanded.get(n.id))) treeRows(n.children || [], byId, expanded, depth + 1, out);
  }
  return out;
}
