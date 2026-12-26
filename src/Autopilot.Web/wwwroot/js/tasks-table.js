import { h, clear, append } from './dom.js';
import { canMoveTo, isUngrouped, foldKey } from './tree.js';
import { sortHeader } from './ui.js';
import { chevronEl, needChipEl, taskCard, groupNode, kidsEl, ageText, shortWhen, lastOf } from './task-row.js';
import { stepDots, visibleDots, isTriageQuestion } from './stepdots.js';

/**
 * The Tasks page list as one table (task 436): columns Task, Triage, Autopilot steps, Labels and Last.
 * Groups are rows with a chevron, a task count and a progress bar; their tasks sit indented under them.
 * With a task open the same rows show as a narrow list beside the shared panel (CSS hides the wide columns).
 */

/** The columns of the wide list (task 646): Labels only when the Columns menu turned them on. */
export const COLUMNS = ['Task', 'Triage', 'Autopilot steps', 'Labels', 'Updated'];
const SORT_KEYS = ['task', 'triage', 'steps', null, 'updated'];
const columnsOf = showLabels => COLUMNS.map((text, i) => ({ text, i, sortKey: SORT_KEYS[i] })).filter(c => showLabels || c.i !== 3);

export { shortWhen, lastOf };
const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
const pad2 = n => String(n).padStart(2, '0');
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
  const dots = visibleDots(card);
  const cur = dots.find(d => d.state === 'problem') || dots.find(d => d.state === 'paused') || dots.find(d => d.state === 'current');
  const tone = !cur ? 'idle'
    : cur.state === 'problem' ? (isTriageQuestion(card, cur) ? 'wait' : 'bad')
      : job ? 'now'
      : cur.state === 'paused' ? 'hold'
        : card.actionDue ? 'wait'
          : cur.id === 'intake' ? 'idle' : 'cur';
  const cls = d => d.state === 'done' ? 'ok' : (d === cur ? tone : '');
  const allDone = dots.length > 0 && dots.every(d => d.state === 'done');
  const doneName = (dots.find(d => d.id === 'done') || {}).step || 'Done';
  let stage = 'Not started';
  if (job) stage = `${cur ? cur.step : (dots.find(d => d.id === 'build') || {}).step || 'Build'} · ${job.step || job.status || 'running'}`;
  else if (cur && cur.id !== 'intake') stage = card.actionLabel ? `${cur.step} · ${card.actionLabel}` : cur.step;
  else if (allDone) stage = doneName;
  // Closed with no known merge: every step is skipped, so the task is over, not "Not started".
  else if (dots.length > 0 && dots.every(d => d.state === 'skipped')) stage = 'Closed';
  return { dots: dots.map(d => ({ step: d.step, id: d.id, state: d.state, cls: cls(d) })), stage, tone: allDone ? 'ok' : tone };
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
  // One chip in plain words: Ready, Needs you, Not triaged. A verdict from older rules keeps its chip and gets the refresh mark.
  const chip = pill.cls === 'ready' ? 'Ready' : pill.cls === 'human' ? 'Needs you' : 'Not triaged';
  let reason = '';
  let action = null;
  let mark = null;
  if (running) reason = 'Triage is running.';
  else if (stale) {
    mark = t.rulesChanged ? 'Triaged under older rules. Triage again to refresh.' : 'The task changed since triage. Triage again to refresh.';
    reason = failed ? `Triage failed. ${mark}` : mark;
    action = 'again';
  } else if (failed) { reason = t ? 'Triage failed; the earlier verdict still stands.' : 'Triage failed; the task is not triaged yet.'; action = t ? 'again' : 'run'; }
  else if (!t) action = 'run';
  if (closed || running) action = null;
  return { chip, cls: pill.cls, reason, action, mark, title: failed && job.message ? job.message : (reason || null) };
}

/** The tooltip of the amber dot: why a task waits (task 646 moves "parked · depends on" out of the row). */
export function waitReason(node) {
  const deps = (node && node.dependsOn) || [];
  const list = deps.map(d => `#${d}`).join(', ');
  if (node && node.parked) return deps.length ? `Parked: waits for ${list}` : 'Parked';
  return deps.length ? `Waits for ${list}` : null;
}

/**
 * The progress bar of a group row. It fills the Autopilot steps cell, as wide as the step dots of a task row (task 838);
 * "26 of 29 done" is its tooltip and aria-valuetext, not text beside it.
 */
function groupSum(c) {
  const total = c.done + c.inProgress + c.needsYou + c.notStarted;
  const words = `${c.done} of ${total} done`;
  return h('div', { class: 'tt-gsum', 'data-part': 'group-sum' },
    h('span', { class: 'tt-prog', role: 'progressbar', title: words, 'aria-valuetext': words, 'aria-valuemin': '0', 'aria-valuemax': String(total), 'aria-valuenow': String(c.done) },
      h('s', {}, h('span', { style: `width:${total ? Math.round(100 * c.done / total) : 0}%` }))));
}

const UNGROUPED_TIP = 'Tasks without a group. Drag one onto a group to move it.';

/**
 * The "Ungrouped" row, in both layouts: a group row without a number, progress or "needs you". It only folds and unfolds
 * (it is not a task, so it is never selected and has no checkbox).
 */
function ungroupedRow(node, { narrow, open, selectMode, showLabels, onToggle }) {
  const count = (node.children || []).length;
  const text = `${count} ${count === 1 ? 'task' : 'tasks'}`;
  const twist = chevronEl('', { open, onToggle });
  twist.setAttribute('aria-label', `${open ? 'Collapse' : 'Expand'} Ungrouped`);
  const attrs = {
    role: 'row', tabindex: '0', 'aria-expanded': String(open), title: UNGROUPED_TIP, 'data-part': 'ungrouped',
    style: 'border-top:1px dashed var(--line)', onclick: onToggle,
    // A key on the chevron is the button's own click; only a key on the row folds from here.
    onkeydown: ev => { if (ev.target && ev.target !== ev.currentTarget) return; if (ev.key === 'Enter' || ev.key === ' ') { ev.preventDefault(); onToggle(); } },
  };
  const name = cls => h('span', { class: `${cls} muted`, style: 'white-space:nowrap;overflow:hidden;text-overflow:ellipsis' }, 'Ungrouped');
  if (narrow) {
    return h('div', { class: `cg tt-item cg-ungrouped${open ? '' : ' closed'}`, ...attrs },
      twist, name('cg-name'), h('span', { class: 'cg-sum' }, text));
  }
  const row = h('div', { class: 'tt-row tt-item tt-group tt-ungrouped', ...attrs });
  append(row, [
    selectMode ? h('span', { class: 'tt-lead' }) : null,
    h('div', { class: 'tt-col tt-c0 tt-task' }, h('div', { class: 'tt-title' }, twist, name('tt-ttl'), h('span', { class: 'tt-count' }, `· ${text}`))),
    h('div', { class: 'tt-col tt-c1' }),
    h('div', { class: 'tt-col tt-c2' }),
    showLabels ? h('div', { class: 'tt-col tt-c3' }) : null,
    h('div', { class: 'tt-col tt-c4' })]);
  return row;
}

/**
 * Draws the table into `box` (task 646). Rows are { node, item, depth } where node is a tree node (or null in a filtered list)
 * and item the list item. The wide list has the columns Task, Triage, Autopilot steps and Updated (Labels when `showLabels`);
 * a checkbox column exists only while `selectMode` is on. `opts`: cards, jobs, expanded, onSelect(id), onMove(id, parentId),
 * check(node), nodes, narrow (the compact tree of cards beside the panel), selectMode, showLabels.
 */
export function renderTable(box, rows, opts) {
  clear(box);
  const { narrow = false, cards = {}, jobs = {}, triageJobs = {}, expanded, onSelect, onMove, check, nodes = [], sort, onSort, selectMode = false, showLabels = false } = opts;
  box.classList.toggle('tt-compact', !!narrow);
  box.classList.toggle('tt-select', !!selectMode && !narrow);
  box.classList.toggle('tt-labels-on', !!showLabels && !narrow);
  const cols = columnsOf(showLabels);
  // The shared sortable header (D-050); its first cell is the checkbox column while Select is on.
  const head = narrow ? sortHeader({
    columns: [{ key: 'task', text: 'Task', sortable: !!onSort, cls: 'tt-col tt-c0' }, { key: 'updated', text: 'Updated', sortable: !!onSort, align: 'end', cls: 'tt-col tt-c4' }],
    sort: sort || { key: null, dir: 'asc' }, onSort,
  }) : sortHeader({
    columns: [...(selectMode ? [{ key: 'lead', text: '', sortable: false, cls: 'tt-lead' }] : []),
      ...cols.map(c => ({ key: c.sortKey || `c${c.i}`, text: c.text, sortable: !!(c.sortKey && onSort), align: c.i === 4 ? 'end' : null, cls: `tt-col tt-c${c.i}` }))],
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

  const kids = [box]; // the container of each depth in the compact tree
  for (const { node, item, depth } of rows) {
    if (isUngrouped(node)) {
      const open = expanded ? expanded.get(foldKey(node)) : true;
      const onToggle = () => { expanded?.set(foldKey(node), !open); opts.onRepaint?.(); };
      const row = ungroupedRow(node, { narrow, open, selectMode, showLabels, onToggle });
      box.append(row);
      if (onMove) {
        // A task dropped here leaves its group; a group stays where it is.
        row.addEventListener('dragover', ev => { ev.preventDefault(); row.classList.add('drop'); });
        row.addEventListener('dragleave', () => row.classList.remove('drop'));
        row.addEventListener('drop', ev => {
          ev.preventDefault(); row.classList.remove('drop');
          const moved = ev.dataTransfer?.getData('text/plain');
          if (moved && canMoveTo(nodes, moved, node.id)) onMove(moved, null);
        });
      }
      if (narrow && open) { const k = kidsEl(); box.append(k); kids[depth + 1] = k; } else kids[depth + 1] = null;
      continue;
    }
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
      // The compact list (task 646): groups are nodes, their children hang off a guide line in a container one level deeper.
      const parent = kids[depth] || box;
      const common = { id, title, onclick, onkeydown, attrs: { draggable: onMove ? 'true' : null } };
      if (isGroup) {
        row = groupNode({ ...common, group, depth });
        parent.append(row);
        if (open) { const k = kidsEl(); parent.append(k); kids[depth + 1] = k; } else kids[depth + 1] = null;
      } else {
        const waitsFor = waitReason(node);
        row = taskCard({ ...common, closed: !!(node && node.closed), card: cards[id], running: jobs[id], item, waitsFor, age: item ? ageText(item) : '' });
        parent.append(row);
      }
      if (onMove) wireDrag(row, id, isGroup ? node : null);
      continue;
    }
    row = h('div', {
      class: `tt-row tt-item${isGroup ? ' tt-group' : ''}${depth ? ' tt-kid' : ''}${node && node.closed ? ' tt-closed' : ''}`,
      role: 'row', tabindex: '0', 'data-id': id, draggable: onMove ? 'true' : null,
      style: depth ? `--depth:${depth}` : null, onclick, onkeydown,
    });

    const view = item && !isGroup ? triageCellView(item, triageJobs[id]) : null;
    const meta = !isGroup ? metaOf(item, node) : '';
    const card = cards[id];
    const hasDots = !!(card && card.dots && card.dots.length);
    // A task shows the shared step dots; a closed task (the tree has it, the list of open items does not) shows its tree status.
    const steps = isGroup ? groupSum(node.counts)
      : hasDots ? stepDots(card, jobs[id], { waitsFor: waitReason(node) })
        : h('div', { class: `tt-stage ${node && node.status === 'done' ? 'ok' : 'idle'}`, 'data-part': 'stage' }, node ? (node.closed ? 'Done · closed' : node.status) : '');
    const labels = ((item && item.labels) || []).filter(l => !DEPENDS.test(l));
    const when = isGroup ? null : lastOf(item);
    const c = isGroup ? gc : null;
    const total = c ? c.done + c.inProgress + c.needsYou + c.notStarted : 0;

    append(row, [
      selectMode ? h('span', { class: 'tt-lead' }, check ? h('label', { class: 'tt-hit', onclick: ev => ev.stopPropagation() }, check(node || item)) : null) : null,
      h('div', { class: 'tt-col tt-c0 tt-task' },
        h('div', { class: 'tt-title' }, chevronEl(id, group), h('span', { class: 'tt-id' }, `#${id}`),
          h('span', { class: 'tt-ttl', title: meta ? `${title}\n${meta}` : title }, title),
          isGroup ? h('span', { class: 'tt-count' }, `· ${total} ${total === 1 ? 'task' : 'tasks'}`) : null, needChipEl(group))),
      // Only the pill: a row has no button (#860). An old verdict says so in the tooltip; Triage again is in the task's ⋯ and the Select bar.
      h('div', { class: 'tt-col tt-c1' }, view ? h('span', { class: 'tt-tri-wrap', title: view.title }, h('span', { class: `tt-tri pill ${view.cls}`, 'data-part': 'tri-chip' }, h('i', { 'aria-hidden': 'true' }), view.chip || 'Unknown')) : null),
      h('div', { class: 'tt-col tt-c2' }, steps),
      showLabels ? h('div', { class: 'tt-col tt-c3 tt-labels' }, labels.map(l => h('span', { class: `tt-label ${labelClass(l)}` }, l))) : null,
      h('div', { class: 'tt-col tt-c4 tt-last', title: when || null }, isGroup ? '' : jobs[id] ? 'running' : shortWhen(when))]);

    if (onMove) wireDrag(row, id, isGroup ? node : null);
    box.append(row);
  }
}

/** Tree nodes to table rows in display order; the tasks of a collapsed group are left out. */
export function treeRows(nodes, byId, expanded, depth = 0, out = []) {
  for (const n of nodes) {
    out.push({ node: n, item: byId[String(n.id)] || null, depth });
    if (n.counts && (!expanded || expanded.get(foldKey(n)))) treeRows(n.children || [], byId, expanded, depth + 1, out);
  }
  return out;
}
