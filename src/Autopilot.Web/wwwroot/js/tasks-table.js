import { h, clear } from './dom.js';
import { canMoveTo } from './tree.js';
import { sortHeader, statusDot } from './ui.js';
import { ringOf, treeTaskRow } from './task-row.js';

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
  const cur = dots.find(d => d.state === 'problem') || dots.find(d => d.state === 'current');
  const tone = !cur ? 'idle'
    : cur.state === 'problem' ? 'bad'
      : job ? 'now'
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

// The shared status dot (D-050) for each step: a failed step is "wait" (red), a step waiting its turn keeps an empty dot with a blue ring.
const DOT_OF = { ok: 'ok', now: 'now', wait: 'wait', bad: 'wait' };

/** Second line of a task row: the pool place, its parked mark and what it waits for. */
function metaOf(item, node) {
  const parts = [];
  if (item && item.assignedTo) parts.push(item.assignedTo);
  if (item && item.inPool) parts.push(`queue #${item.poolPosition}`);
  if (node && node.parked) parts.push('parked');
  if (node && node.dependsOn && node.dependsOn.length) parts.push(`depends on ${node.dependsOn.map(d => `#${d}`).join(', ')}`);
  return parts.join(' · ');
}

/** A triage job of the row: running now, or the last one failed. */
function triageNote(job) {
  if (!job) return null;
  if (job.isActive) return h('span', { class: 'tt-note now' }, 'triage running');
  if (job.status === 'failed') return h('span', { class: 'tt-note bad', title: job.message || 'See the job log.' }, 'triage failed');
  return null;
}

function stepsCell(s) {
  return h('div', { class: 'tt-steps' },
    h('ol', { class: 'tt-dots', 'aria-label': 'Autopilot steps' }, s.dots.map(d => {
      const dot = statusDot(DOT_OF[d.cls] || '', `${d.step}: ${d.state}`);
      if (d.cls === 'cur') dot.classList.add('cur');
      return h('li', { class: `tt-step ${d.cls}`, title: `${d.step}: ${d.state}` }, dot);
    })),
    h('div', { class: `tt-stage ${s.tone}`, 'data-part': 'stage' }, s.stage));
}

/**
 * Draws the table into `box`. Rows are { node, item, depth } where node is a tree node (or null in a filtered list)
 * and item the list item. `opts`: cards, jobs, selectedId, expanded, onSelect(id), onMove(id, parentId), check(node), nodes.
 */
export function renderTable(box, rows, opts) {
  clear(box);
  const { narrow = false, cards = {}, jobs = {}, triageJobs = {}, expanded, onSelect, onMove, check, nodes = [], sort, onSort } = opts;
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
    if (narrow) {
      // The narrow list beside the panel: the shared one-line tree row with the status ring (task 586).
      const c = isGroup ? node.counts : null;
      row = treeTaskRow({
        id, title, depth, onclick, onkeydown, closed: !!(node && node.closed),
        group: isGroup ? { open, openCount: c.inProgress + c.needsYou + c.notStarted, needsYou: c.needsYou, onToggle: () => { expanded.set(node.id, !open); opts.onRepaint?.(); } } : null,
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
      isGroup ? h('button', {
        type: 'button', class: 'tt-twist', 'aria-expanded': String(open), 'aria-label': `${open ? 'Collapse' : 'Expand'} #${id}`,
        onclick: ev => { ev.stopPropagation(); expanded.set(node.id, !open); opts.onRepaint?.(); },
      }, h('span', { 'aria-hidden': 'true' }, open ? '▾' : '▸')) : null);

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

    const pill = item && !isGroup ? triagePill(item) : null;
    const stale = item && item.triage && item.triage.stale;
    // A group, or a closed task (the tree has it, the list of open items does not), shows its tree status instead of dots.
    const status = n => h('div', { class: 'tt-steps' }, h('div', { class: `tt-stage ${n.status === 'needs you' ? 'wait' : n.status === 'done' ? 'ok' : 'idle'}`, 'data-part': 'stage' }, n.closed && !n.counts ? 'Done · closed' : n.status));
    const steps = isGroup || (!item && node) ? status(node) : stepsCell(stepsOf(cards[id], jobs[id]));
    const labels = ((item && item.labels) || []).filter(l => !DEPENDS.test(l));
    const when = isGroup ? null : lastOf(item);

    row.append(lead,
      h('div', { class: 'tt-col tt-c0 tt-task' },
        h('div', { class: 'tt-title' }, h('span', { class: 'tt-id' }, `#${id}`), h('span', { class: 'tt-ttl', title }, title)),
        metaLine),
      h('div', { class: 'tt-col tt-c1' }, pill ? h('span', { class: `tt-tri ${pill.cls}` }, h('i', { 'aria-hidden': 'true' }), pill.text) : null,
        stale ? h('span', { class: 'tt-stale', title: 'The text changed since triage' }, 'stale') : null,
        triageNote(triageJobs[id])),
      h('div', { class: 'tt-col tt-c2' }, steps),
      h('div', { class: 'tt-col tt-c3 tt-labels' }, labels.map(l => h('span', { class: `tt-label ${labelClass(l)}` }, l))),
      h('div', { class: 'tt-col tt-c4 tt-last', title: when || null }, shortWhen(when)));

    if (onMove) wireDrag(row, id, isGroup ? node : null);
    box.append(row);
  }
}

/** Tree nodes to table rows in display order; the tasks of a collapsed group are left out. */
export function treeRows(nodes, byId, expanded, depth = 0, out = []) {
  for (const n of nodes) {
    out.push({ node: n, item: byId[String(n.id)] || null, depth });
    if (n.counts && (!expanded || expanded.get(n.id))) treeRows(n.children || [], byId, expanded, depth + 1, out);
  }
  return out;
}
