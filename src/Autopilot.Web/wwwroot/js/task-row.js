import { h, append } from './dom.js';

/**
 * The one-line row of a task list (task 586): chevron or indent, #number, the title on one line, a status ring at the right.
 * The Tasks list uses it now; the Pipeline list takes the same function. Rows sit on the `.tree-row` indent lines.
 */

/**
 * The ring of a task from its pipeline card: the state class (the .dot classes: ok, now, wait, human (also amber for a usage limit pause), '' = not reached),
 * the share of steps done, whether the current step is a waiting turn (blue border) and the tooltip.
 */
export function ringOf(card, job) {
  const dots = (card && card.dots) || [];
  const total = dots.length;
  const done = dots.filter(d => d.state === 'done' || d.state === 'skipped').length;
  const skipped = dots.filter(d => d.state === 'skipped');
  const failed = dots.findIndex(d => d.state === 'problem');
  const paused = dots.findIndex(d => d.state === 'paused');
  const curAt = failed >= 0 ? failed : paused >= 0 ? paused : dots.findIndex(d => d.state === 'current');
  const cur = curAt >= 0 ? dots[curAt] : null;
  const allDone = total > 0 && done === total;
  let state = '', word = 'not started', blue = false;
  if (allDone) { state = 'ok'; word = 'done'; }
  else if (cur && cur.state === 'problem') { state = 'wait'; word = 'failed'; }
  else if (cur && job) { state = 'now'; word = 'running'; }
  else if (cur && cur.state === 'paused') { state = 'human'; word = 'paused: usage limit'; }
  else if (cur && card.actionDue) { state = 'human'; word = 'waits for you'; }
  else if (cur && cur.step !== 'Start') { blue = true; word = 'waiting'; }
  else if (!cur && skipped.length) { state = 'skip'; word = 'skipped'; }
  const lastSkip = skipped[skipped.length - 1];
  const title = allDone ? `All ${total} steps done`
    : !cur && lastSkip ? `Step ${dots.indexOf(lastSkip) + 1} of ${total}: ${lastSkip.step} · skipped`
    : cur && cur.step !== 'Start' ? `Step ${curAt + 1} of ${total}: ${cur.step} · ${word}`
      : 'Not started';
  return { state, fill: total ? Math.round(100 * done / total) : 0, blue, title };
}

/** The ring element: a small `.dot` that fills by the share of steps done. */
export function ringEl(ring) {
  return h('span', {
    class: `dot ring${ring.state ? ' ' + ring.state : ''}${ring.blue ? ' cur' : ''}`, role: 'img',
    style: `--fill:${ring.fill}%`, 'data-state': ring.state || 'none', 'data-fill': String(ring.fill),
    title: ring.title, 'aria-label': ring.title,
  });
}

/** The chevron button of a group row, or the gap of a task row (shared by the narrow row and the full table). */
export function chevronEl(id, group) {
  return group
    ? h('button', {
      type: 'button', class: 'tt-twist', 'aria-expanded': String(group.open), 'aria-label': `${group.open ? 'Collapse' : 'Expand'} #${id}`,
      onclick: ev => { ev.stopPropagation(); group.onToggle?.(); },
    }, h('span', { class: 'tt-chev', 'aria-hidden': 'true' }, group.open ? '▾' : '▸'))
    : h('span', { class: 'tt-twist-gap', 'aria-hidden': 'true' });
}

/** The small red "needs you" chip of a group, or null. */
export function needChipEl(group) {
  return group && group.needsYou ? h('span', { class: 'tt-need', title: `${group.needsYou} need${group.needsYou === 1 ? 's' : ''} you` }, 'needs you') : null;
}

/** The progress bar of a group: the closed tasks out of all of them (D-068); it replaces the count of open tasks. */
export function progressEl(group) {
  if (!group) return null;
  const total = group.total || 0, done = group.done || 0;
  return h('span', {
    class: 'tt-prog tt-gprog', role: 'progressbar', title: `${done} of ${total} closed`,
    'aria-valuemin': '0', 'aria-valuemax': String(total), 'aria-valuenow': String(done),
  }, h('s', {}, h('span', { style: `width:${total ? Math.round(100 * done / total) : 0}%` })));
}

/**
 * A tree row. `o`: id, title, depth, group (null, or { open, done, total, needsYou, onToggle }), ring ({state, fill, blue, title}),
 * last (the Last text), noGap (no chevron gap on a task row), selected, closed, extra (class names), attrs (more attributes) and the handlers onclick, onkeydown.
 */
export function treeTaskRow(o) {
  const { id, title, depth = 0, group = null, ring = null, last = null, noGap = false } = o;
  const row = h('div', {
    class: `tree-row tt-item${group ? ' tree-group tt-group' : ' tree-task'}${depth ? ' tt-kid' : ''}${o.closed ? ' tt-closed' : ''}${o.selected ? ' selected' : ''}${o.extra ? ' ' + o.extra : ''}`,
    role: 'row', tabindex: '0', 'data-id': String(id), style: `--depth:${depth}`, title,
    ...(o.attrs || {}), onclick: o.onclick, onkeydown: o.onkeydown,
  });
  // dom.js append skips null: native append would write the text "null" for a missing chip or ring.
  append(row, [
    noGap && !group ? null : chevronEl(id, group),
    h('span', { class: 'tt-id' }, `#${id}`),
    h('span', { class: 'tt-ttl', title }, title),
    needChipEl(group),
    progressEl(group),
    last ? h('span', { class: 'tt-last' }, last) : null,
    ring ? ringEl(ring) : null]);
  return row;
}
