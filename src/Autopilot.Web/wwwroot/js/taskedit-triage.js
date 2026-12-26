import { h, ago } from './dom.js';
import { isNotSignedInText, notSignedInBanner } from './claudeaccount.js';

/** True when the text changed after the verdict (or the verdict was made on other text). No verdict is never stale. */
export function isStale(triage, { textChangedAt, text } = {}) {
  if (!triage) return false;
  if (triage.text !== undefined && text !== undefined && triage.text !== text) return true;
  if (textChangedAt && triage.triagedAt) return new Date(textChangedAt).getTime() > new Date(triage.triagedAt).getTime();
  return false;
}

/** Triage's detailed description of a badly described item (ADR 0156); null when there is none. */
export function detailedDescription(d) {
  if (!d) return null;
  const part = (heading, items) => (items && items.length
    ? [h('h6', {}, heading), h('ul', {}, items.map(t => h('li', {}, t)))] : null);
  return h('div', { class: 'te-detail', 'data-part': 'triage-detail' },
    h('h5', {}, 'Detailed description (by Autopilot triage)'),
    d.asked ? [h('h6', {}, 'What is asked'), h('p', {}, d.asked)] : null,
    part('What the code shows', d.context),
    part('Expected behaviour', d.expected),
    part('Open points', d.openPoints));
}

/**
 * The Triage section body: verdict pill, risk tag, reasons, triaged time; when stale a banner. It has no run
 * action: Triage and Add to pool are in the next-step bar of the task panel (D-087). Stays editable in tracker projects.
 * Returns the element with `update(next)` to redraw and `stale`.
 */
export function TriageCard({ triage = null, textChangedAt, text, dirty = false, onStale } = {}) {
  const el = h('div', { class: 'te-triage' });
  const state = { triage, textChangedAt, text, dirty };

  const draw = () => {
    const t = state.triage;
    const stale = isStale(t, state);
    el.stale = stale;
    if (onStale) onStale(stale);
    el.replaceChildren();
    if (stale) el.append(h('div', { class: 'te-stale banner', role: 'status' }, 'Triage is stale'));
    if (t) {
      const ready = t.verdict === 'agent-ready';
      el.append(h('div', { class: 'te-verdict-row' },
        h('span', { class: 'chip te-verdict ' + (ready ? 'ok' : 'warn') }, t.verdict || 'Unknown'),
        t.risk ? h('span', { class: 'te-risk' }, `risk: ${t.risk}`) : null,
        t.triagedAt ? h('span', { class: 'te-triaged-at' }, `triaged ${ago(t.triagedAt)}`) : null));
      const reasons = h('ul', { class: 'te-reasons' });
      for (const r of t.reasons || []) reasons.append(h('li', {}, r));
      el.append(reasons);
      const detail = detailedDescription(t.detailedDescription);
      if (detail) el.append(detail);
      const signedOut = (t.reasons || []).find(isNotSignedInText);
      if (signedOut) el.append(notSignedInBanner(signedOut));
    } else {
      el.append(h('p', { class: 'te-triage-empty' }, 'Not triaged yet'));
    }
  };

  el.update = next => { Object.assign(state, next); draw(); };
  draw();
  return el;
}
