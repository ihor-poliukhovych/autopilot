import { h, toast } from './dom.js';
import { post } from './api.js';

/**
 * The Investigation tab body of a task (ADR 0133). `investigation` is the task's `investigation` from the detail:
 * { enabled, isQuestion, hasReport, outcome, markdown, at, stale }. Shows the report (the answer first, then the evidence, the
 * affected scope, the options and the draft reply) and the outcome the investigation led to, and at the foot the 'Investigate'
 * button (POST /projects/<key>/tasks/<id>/investigate, a background job like Re-triage). `start()` is injectable for tests.
 */
export function investigationPanel({ investigation, projectKey, id, start, onStarted } = {}) {
  const v = investigation || {};
  const run = start || (() => post(`/projects/${encodeURIComponent(projectKey)}/tasks/${encodeURIComponent(id)}/investigate`));
  const el = h('div', { class: 'te-spec te-investigation', 'data-part': 'te-investigation' });
  const outcome = { 'needs-human': 'A person decides', close: 'No change needed', 'agent-ready': 'Ready for an agent' }[v.outcome];
  const chips = [];
  if (v.isQuestion) chips.push(h('span', { class: 'chip', 'data-part': 'te-inv-kind' }, 'Question'));
  if (v.hasReport && outcome) chips.push(h('span', { class: 'chip', 'data-part': 'te-inv-outcome' }, outcome));
  if (v.stale) chips.push(h('span', { class: 'chip pill warn', 'data-part': 'te-inv-stale' }, 'The text changed after this report'));
  el.append(h('div', { class: 'te-spec-head' }, h('h3', { class: 'te-spec-title' }, 'Investigation'), ...chips));

  if (v.hasReport) {
    el.append(h('pre', { class: 'te-inv-report', 'data-part': 'te-inv-report', style: 'white-space: pre-wrap' }, v.markdown || ''));
  } else {
    el.append(h('p', { class: 'te-empty muted', 'data-part': 'te-inv-empty' }, v.isQuestion
      ? 'Not investigated yet. Autopilot investigates a question after triage; Investigate does it now.'
      : 'Not investigated. Use Investigate when this task is a question to answer, not a change to make.'));
  }

  const button = h('button', { type: 'button', class: 'bt p te-inv-start', 'data-part': 'te-inv-start' }, v.hasReport ? 'Investigate again' : 'Investigate');
  if (!v.enabled) {
    button.disabled = true;
    button.setAttribute('title', 'Investigations are turned off for this project (investigate.enabled).');
  }
  button.addEventListener('click', async () => {
    button.disabled = true;
    try { await run(); toast('Investigation started.'); if (onStarted) onStarted(); }
    catch (e) { toast((e && e.message) || 'Could not start the investigation.', true); }
    finally { button.disabled = !v.enabled; }
  });
  const foot = h('div', { class: 'te-spec-foot' }, button);
  if (!v.enabled) foot.append(h('span', { class: 'te-spec-hint muted', 'data-part': 'te-inv-off' }, 'Investigations are turned off for this project.'));
  el.append(foot);
  return el;
}
