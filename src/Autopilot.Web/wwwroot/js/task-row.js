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
  // Merged by the pool is done work (green); a parked task says why in its tooltip, not "not started".
  const status = card && card.status;
  if (!allDone && status && status.pill === 'Merged') { state = 'ok'; word = 'merged'; blue = false; }
  const lastSkip = skipped[skipped.length - 1];
  const title = allDone ? `All ${total} steps done`
    : status && status.pill === 'Merged' ? status.text
    : status && !cur && /^Parked/.test(status.text) ? status.text
    : !cur && lastSkip ? `Step ${dots.indexOf(lastSkip) + 1} of ${total}: ${lastSkip.step} · skipped`
    : cur && cur.step !== 'Start' ? `Step ${curAt + 1} of ${total}: ${cur.step} · ${word}`
      : 'Not started';
  return { state, fill: total ? Math.round(100 * done / total) : 0, blue, title, circles: { card, running: !!job } };
}


/**
 * The step strip of a task (tasks 626, 632): one pill per step up to the furthest step reached, named. A pill is green when
 * done, red when it failed, amber when it waits for a person or a usage limit paused it, blue while an agent works on it.
 * The last pill may carry the card's own name for it ("Merged", "Review draft", "Gate failed"), and a line under the pills
 * says why, in the colour of the card's status tone (red failure, amber waits for you, green merged or done).
 */
export function stripOf(card, running = false) {
  const dots = (card && card.dots) || [];
  const status = (card && card.status) || null;
  let last = -1;
  dots.forEach((d, i) => { if (d.state !== 'pending') last = i; });
  if (dots.length && dots.every(d => d.state === 'done')) last = dots.length - 1;
  const shown = dots.slice(0, Math.max(last, 0) + 1);
  const pills = shown.map((d, i) => {
    const cls = d.state === 'done' ? 'g' : d.state === 'problem' ? 'r' : d.state === 'paused' ? 'a'
      : d.state === 'current' ? (running ? 'b' : card.actionDue ? 'a' : 'c') : '';
    const text = i === shown.length - 1 && status && status.pill ? status.pill : d.step;
    return { step: d.step, state: d.state, cls, text };
  });
  // A merge by the pool and the closing of a task are green whatever the last stored run says.
  if (status && status.pill === 'Merged' && pills.length) pills[pills.length - 1].cls = 'g';
  return { pills, note: status ? { text: status.text, tone: status.tone } : null };
}

/** The wide list's strip: the named pills and the line under them. */
export function stepStripEl(card, job) {
  const { pills, note } = stripOf(card, !!job);
  if (!pills.length) pills.push({ step: '', state: 'current', cls: 'c', text: 'Not started' });
  // The same cell holds the numbered circles for a phone width: CSS shows the named pills or the circles, never both.
  return h('div', { class: 'tt-strip', 'data-part': 'strip' },
    h('div', { class: 'tt-circles', 'data-part': 'phone-circles' }, circlesEl({ card, running: !!job }, false)),
    h('div', { class: 'strip', role: 'list' }, pills.map(p => h('span', { class: `st${p.cls ? ' ' + p.cls : ''}`, role: 'listitem', 'data-step': p.step, 'data-state': p.state, title: `${p.step}${p.state === 'pending' ? '' : ' · ' + p.state}` }, p.text))),
    note ? h('div', { class: `act ${note.tone || ''}`, 'data-part': 'status' }, note.text) : null);
}

/** The legend of the circles: "1 Start · 2 Qualify … 7 Done". */
export function legendText(names) {
  // The names come from the cards' own steps (PipelineSteps.Steps on the server), never from a list kept here.
  return (names || []).map((n, i) => `${i + 1} ${n}`).join(' · ');
}

/** The compact list's strip: seven numbered circles with a tooltip each, and the status line (the legend is under the list header). */
export function circlesEl({ card, running }, withNote = true) {
  const dots = (card && card.dots) || [];
  const status = card && card.status;
  const { pills } = stripOf(card, running);
  const stateOf = d => d.state === 'done' ? 'g' : d.state === 'problem' ? 'r' : d.state === 'paused' ? 'a'
    : d.state === 'current' ? (running ? 'b' : card.actionDue ? 'a' : 'c') : '';
  const names = dots.map(d => d.step);
  const sub = h('span', { class: 'tt-sub', 'data-part': 'circles', title: legendText(names) },
    h('span', { class: 'circs', role: 'list' }, dots.map((d, i) => {
      const nm = pills[i] ? pills[i].text : d.step;
      return h('span', { class: `circ ${stateOf(d)}`.trim(), role: 'listitem', 'data-state': d.state, 'aria-label': `${i + 1} ${nm}`, title: `${i + 1} ${nm}${d.state === 'pending' ? '' : ' · ' + d.state}` }, String(i + 1));
    })),
    withNote && status ? h('span', { class: `act ${status.tone || ''}` }, status.text) : null);
  return sub;
}

/** The small legend of the numbered circles, once above a compact list. */
export function legendEl(names, phoneOnly = false) {
  return h('div', { class: phoneOnly ? 'tt-legend tt-legend-phone' : 'tt-legend', 'data-part': phoneOnly ? 'legend-phone' : 'legend' }, legendText(names));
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
    // The status circle sits left of the number, in the slot the chevron or the gap leaves (owner, 2 Dec): the title keeps the full width.
    group ? chevronEl(id, group) : ring ? h('span', { class: 'tt-ring-slot' }, ringEl(ring)) : noGap ? null : chevronEl(id, group),
    h('span', { class: 'tt-id' }, `#${id}`),
    h('span', { class: 'tt-ttl', title }, title),
    needChipEl(group),
    progressEl(group),
    last ? h('span', { class: 'tt-last' }, last) : null,
    ring && ring.circles && ring.circles.card && ring.circles.card.dots ? circlesEl(ring.circles) : null]);
  return row;
}
