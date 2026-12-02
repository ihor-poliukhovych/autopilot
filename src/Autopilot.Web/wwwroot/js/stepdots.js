import { h } from './dom.js';

/**
 * The shared step dots (task 646, frames 2, 5, 8): the steps of a task as dots joined by a line, no numbers, the same
 * component in every list. The names come from the card's own dots (PipelineSteps.Steps on the server), never from a list here.
 * Dot states: done (green), run (blue ring: the agent works or the step waits for its turn), wait (amber: a person, a dependency
 * or a usage limit), bad (red: failed), '' (hollow: not reached). Each dot's tooltip is the step name and its state.
 */

const WORDS = { done: 'done', run: 'running', turn: 'waiting for its turn', wait: 'waits', bad: 'failed', skip: 'skipped', '': 'not reached' };

/**
 * The state of every step of a card. `job` is truthy while an agent works on the task. `waitsFor` (optional text) marks the
 * current step as waiting for a dependency or a parking reason; a card status that starts with "Parked" does the same.
 * Returns { dots: [{ step, cls, state, title }], note } where note is the text for the whole strip (the reason a dot waits).
 */
export function dotStates(card, job = null, waitsFor = null) {
  const dots = (card && card.dots) || [];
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
      if (d.state === 'problem') cls = job ? 'run' : 'bad';
      else if (d.state === 'paused') { cls = 'wait'; word = 'paused: usage limit'; }
      else if (job) cls = 'run';
      else if (reason) { cls = 'wait'; word = reason; }
      else if (card.actionDue) { cls = 'wait'; word = 'waits for you'; }
      else if (d.step !== dots[0].step) cls = 'turn';
    }
    const text = word || WORDS[cls];
    return { step: d.step, cls, state: d.state, title: `${d.step} · ${text}` };
  });
  return { dots: out, note: reason || null };
}

/** The strip: dots joined by a line that is green up to the last step reached. */
export function stepDots(card, job = null, { waitsFor = null, className = '' } = {}) {
  const { dots, note } = dotStates(card, job, waitsFor);
  const label = dots.map(d => d.title).join(', ');
  const parts = [];
  dots.forEach((d, i) => {
    if (i) parts.push(h('b', { class: `sd-l${dots[i].cls === 'done' || (dots[i - 1].cls === 'done' && dots[i].cls) ? ' done' : ''}`, 'aria-hidden': 'true' }));
    parts.push(h('i', { class: `sd-d${d.cls ? ' ' + d.cls : ''}`, 'data-step': d.step, 'data-state': d.cls || 'none', title: d.title }));
  });
  return h('span', { class: `sd${className ? ' ' + className : ''}`, 'data-part': 'step-dots', role: 'img', 'aria-label': label || 'No steps', title: note || null }, parts);
}
