// The buttons of the Tasks page outside the task panel (#860, D-087): the group panel and the Select bar. Each shows at most
// one blue button, the next step valid now, and ⋯ with the rest in flow order. The contract is the "Group panel" and
// "Select bar" sections of docs/design/button-design/page-tasks.html. Both models are pure, so the tests read them directly.

const lower = v => String(v || '').toLowerCase();
const isClosed = item => !!(item && (item.closed || lower(item.state) === 'closed' || lower(item.state) === 'done'));

/** A task the pool could take now: open, triaged agent-ready (the row's "Ready" pill) and not in the pool queue yet. */
export const readyOutsidePool = item => !!item && !isClosed(item) && !item.inPool && !!item.triage && item.triage.label === 'agent-ready';

/** The ids of the open tasks of a group and its sub-groups (not the sub-groups themselves). */
export function openTaskIds(group, out = []) {
  for (const n of (group && group.children) || []) {
    if (n.counts) { openTaskIds(n, out); continue; }
    if (!n.closed) out.push(String(n.id));
    openTaskIds(n, out);
  }
  return out;
}

/**
 * The group panel's row: { primary, line, menu, ready }. primary is "Add N ready to the pool" while some ready tasks of the
 * group are outside the pool, "Open the final PR" when every task is done and the pool merges into an integration branch,
 * and null when nothing waits. items: the list items of the page (id, triage, inPool, state). opts.integration: false when
 * the project has no integration branch (then there is no final PR to open). opts.canMove: false when no group can take it.
 */
export function groupModel(group, items, { integration = true, canMove = true, readOnly = false } = {}) {
  const byId = new Map((items || []).map(i => [String(i.id), i]));
  const ready = openTaskIds(group).filter(id => readyOutsidePool(byId.get(id)));
  const c = (group && group.counts) || { done: 0, inProgress: 0, needsYou: 0, notStarted: 0 };
  const total = c.done + c.inProgress + c.needsYou + c.notStarted;
  const done = total > 0 && c.done === total;
  const closed = !!(group && group.closed);
  const n = ready.length;
  let primary = null;
  let line;
  if (n && !closed) {
    primary = { action: 'add-ready', label: `Add ${n} ready to the pool` };
    line = `${n} open ${n === 1 ? 'task is' : 'tasks are'} ready and not in the pool`;
  } else if (done && integration && !closed) {
    primary = { action: 'final-pr', label: 'Open the final PR' };
    line = 'Every task of the group is done. The final PR takes the integration branch to main.';
  } else if (closed) line = 'The group is closed.';
  else if (done) line = 'Every task of the group is done.';
  else line = 'Nothing waits on you: no ready task is outside the pool.';
  // A tracker project's groups come from the tracker (ADR 0094): nothing here writes, only the run of the open tasks is offered.
  const menu = readOnly ? [
    closed ? null : { action: 'run-pool-group', label: 'Run pool for this group…' },
  ].filter(Boolean) : [
    { action: 'new-task', label: '+ New task in this group' },
    { action: 'new-subgroup', label: '+ New sub-group' },
    closed ? null : { action: 'run-pool-group', label: 'Run pool for this group…' },
    canMove ? { action: 'move-group', label: 'Move group…' } : null,
    closed ? { action: 'reopen-group', label: 'Reopen group' } : { action: 'close-group', label: 'Close group', hint: 'Undo for 10 s', danger: true },
  ].filter(Boolean);
  return { primary, line, menu, ready };
}

/**
 * The Select bar: { say, primary, menu }. "Add to the pool" is blue only when it fits every ticked row (open, not in the
 * pool yet); otherwise there is no blue button. ⋯ holds Triage again, Remove from the pool (when every row is in the pool)
 * and Move to a group… (when the project has a group). selected: the list items of the ticked rows (null for a row the list
 * does not have, such as a closed task).
 */
export function selectModel(selected, { groups = true } = {}) {
  const list = selected || [];
  const all = pick => list.length > 0 && list.every(i => !!i && pick(i));
  const primary = all(i => !isClosed(i) && !i.inPool) ? { action: 'add-to-pool', label: 'Add to the pool' } : null;
  const menu = [
    { action: 'triage-again', label: 'Triage again' },
    all(i => i.inPool) ? { action: 'remove-from-pool', label: 'Remove from the pool' } : null,
    groups ? { action: 'move', label: 'Move to a group…' } : null,
  ].filter(Boolean);
  return { say: `${list.length} selected`, primary, menu };
}
