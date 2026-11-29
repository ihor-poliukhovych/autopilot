import { h, clear, ago } from './dom.js';
import { canMoveTo } from './tree.js';

/**
 * The Tasks page list as one table (task 436): columns Task, Triage, Autopilot steps, Labels and Last.
 * Groups are rows with a chevron, a task count and a progress bar; their tasks sit indented under them.
 * With a task open the same rows show as a narrow list beside the shared panel (CSS hides the wide columns).
 */

export const COLUMNS = ['Task', 'Triage', 'Autopilot steps', 'Labels', 'Last'];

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

const labelClass = l => /^P1$/i.test(l) ? 'p1' : /^P2$/i.test(l) ? 'p2' : '';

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
    h('ol', { class: 'tt-dots', 'aria-label': 'Autopilot steps' }, s.dots.map(d =>
      h('li', { class: `tt-dot ${d.cls}`, title: `${d.step}: ${d.state}` }, h('span', { class: 'sr-only' }, `${d.step}: ${d.state}`)))),
    h('div', { class: `tt-stage ${s.tone}`, 'data-part': 'stage' }, s.stage));
}

/**
 * Draws the table into `box`. Rows are { node, item, depth } where node is a tree node (or null in a filtered list)
 * and item the list item. `opts`: cards, jobs, selectedId, expanded, onSelect(id), onMove(id, parentId), check(node), nodes.
 */
export function renderTable(box, rows, opts) {
  clear(box);
  const { cards = {}, jobs = {}, triageJobs = {}, expanded, onSelect, onMove, check, nodes = [] } = opts;
  const head = h('div', { class: 'tt-row tt-head', role: 'row', title: onMove ? 'Drop a task here to take it out of its group' : null },
    h('span', { class: 'tt-lead', 'aria-hidden': 'true' }),
    COLUMNS.map((c, i) => h('span', { class: `tt-col tt-c${i}`, role: 'columnheader' }, c)));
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

  for (const { node, item, depth } of rows) {
    const id = String(node ? node.id : item.id);
    const isGroup = !!(node && node.counts);
    const open = isGroup && expanded ? expanded.get(node.id) : true;
    const title = node ? node.title : item.title;
    const row = h('div', {
      class: `tt-row tt-item${isGroup ? ' tt-group' : ''}${depth ? ' tt-kid' : ''}${node && node.closed ? ' tt-closed' : ''}`,
      role: 'row', tabindex: '0', 'data-id': id, draggable: onMove ? 'true' : null,
      style: depth ? `--depth:${depth}` : null,
      onclick: () => onSelect(id),
      onkeydown: ev => { if (ev.key === 'Enter' || ev.key === ' ') { ev.preventDefault(); onSelect(id); } },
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
    const labels = (item && item.labels) || [];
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
      h('div', { class: 'tt-col tt-c4 tt-last' }, when ? ago(when) : ''));

    if (onMove) {
      row.addEventListener('dragstart', ev => { ev.dataTransfer?.setData('text/plain', id); row.classList.add('dragging'); });
      row.addEventListener('dragend', () => row.classList.remove('dragging'));
      if (isGroup) {
        row.addEventListener('dragover', ev => { ev.preventDefault(); row.classList.add('drop'); });
        row.addEventListener('dragleave', () => row.classList.remove('drop'));
        row.addEventListener('drop', ev => {
          ev.preventDefault(); row.classList.remove('drop');
          const moved = ev.dataTransfer?.getData('text/plain');
          if (moved && moved !== id && canMoveTo(nodes, moved, node.id)) onMove(moved, node.id);
        });
      }
    }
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
