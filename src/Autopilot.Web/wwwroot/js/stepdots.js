import { h } from './dom.js';

/**
 * The shared step dots (task 646, frames 2, 5, 8): the steps of a task as dots joined by a line, no numbers, the same
 * component in every list. The names and ids come from the card's own dots (the Core registry, via PipelineSteps on the server),
 * never from a list here. Dot states: done (green, passed), run (blue ring: running), wait (amber: needs a person, a dependency
 * or a usage limit), bad (red: failed), '' (hollow: waiting). Each dot's tooltip is "Step · status".
 */

// The five status words of every step: waiting, running, passed, failed, needs a person ('paused: usage limit' and a parking reason stay as they are).
const WORDS = { done: 'passed', run: 'running', turn: 'waiting', wait: 'needs a person', bad: 'failed', skip: 'skipped', '': 'waiting' };

/**
 * The dots a card draws: not marked hidden, and in the card's visibleSteps; without that list, in the ids of its stages (what the
 * Pipeline panel draws); a card with neither draws every dot (an older payload).
 */
export function visibleDots(card) {
  let ids = null;
  if (card && Array.isArray(card.visibleSteps)) ids = card.visibleSteps;
  else if (card && Array.isArray(card.stages) && card.stages.length) ids = card.stages.map(s => s.id).filter(Boolean);
  return ((card && card.dots) || []).filter(d => !d.hidden && (!ids || ids.includes(d.id)));
}

/** True for the Triage dot of a task whose triage asked a question: a person answers, nothing failed. */
export const isTriageQuestion = (card, d) => !!card && !!d && d.id === 'intake' && d.state === 'problem' && card.actionLabel === 'Answer';

/**
 * The state of every step of a card. `job` is truthy while an agent works on the task. `waitsFor` (optional text) marks the
 * current step as waiting for a dependency or a parking reason; a card status that starts with "Parked" does the same.
 * Returns { dots: [{ step, cls, state, title }], note } where note is the text for the whole strip (the reason a dot waits).
 */
export function dotStates(card, job = null, waitsFor = null) {
  // A stage the project's pipeline does not run is not drawn (#413).
  // Only the steps the card says are visible are drawn, like the detail stepper; an older card without the list draws every dot.
  const dots = visibleDots(card);
  const status = card && card.status;
  const merged = !!(status && status.pill === 'Merged');
  const parked = status && /^Parked/.test(status.text || '') ? status.text : null;
  const cur = dots.find(d => d.state === 'problem') || dots.find(d => d.state === 'paused') || dots.find(d => d.state === 'current');
  const reason = waitsFor || parked;
  const out = dots.map(d => {
    let cls = '';
    let word = null;
    if (d.state === 'done' || (merged && d === cur)) cls = 'done';
    else if (d.state === 'skipped') cls = 'skip';
    else if (d === cur) {
      if (d.state === 'problem') cls = job ? 'run' : isTriageQuestion(card, d) ? 'wait' : 'bad';
      else if (d.state === 'paused') { cls = 'wait'; word = 'paused: usage limit'; }
      else if (job) cls = 'run';
      else if (reason) { cls = 'wait'; word = reason; }
      else if (card.actionDue) { cls = 'wait'; word = 'needs a person'; }
      else if (d.id !== dots[0].id) cls = 'turn';
    }
    const text = word || WORDS[cls];
    return { step: d.step, id: d.id, cls, state: d.state, title: `${d.step} · ${text}` };
  });
  return { dots: out, note: reason || null };
}

/** The strip: dots joined by a line that is green up to the last step reached. */
export function stepDots(card, job = null, { waitsFor = null, className = '' } = {}) {
  const { dots, note } = dotStates(card, job, waitsFor);
  const label = dots.map(d => d.title).join(', ');
  const parts = [];
  dots.forEach((d, i) => {
    // The line is green up to the last done step before a skipped one, then unlit until Done.
    const lit = dots[i] && i && (dots[i].cls === 'done' ? dots[i - 1].cls !== 'skip' : dots[i - 1].cls === 'done' && dots[i].cls && dots[i].cls !== 'skip');
    if (i) parts.push(h('b', { class: `sd-l${lit ? ' done' : ''}`, 'aria-hidden': 'true' }));
    parts.push(h('i', { class: `sd-d${d.cls ? ' ' + d.cls : ''}`, 'data-step': d.step, 'data-id': d.id, 'data-state': d.cls || 'none', title: d.title }));
  });
  return h('span', { class: `sd${className ? ' ' + className : ''}`, 'data-part': 'step-dots', role: 'img', 'aria-label': label || 'No steps', title: note || null }, parts);
}
