import { h, ago, ask } from './dom.js';
import { isNotSignedInText, notSignedInBanner } from './claudeaccount.js';

/** True when the text changed after the verdict (or the verdict was made on other text). No verdict is never stale. */
export function isStale(triage, { textChangedAt, text } = {}) {
  if (!triage) return false;
  if (triage.text !== undefined && text !== undefined && triage.text !== text) return true;
  if (textChangedAt && triage.triagedAt) return new Date(textChangedAt).getTime() > new Date(triage.triagedAt).getTime();
  return false;
}

/**
 * Starts a triage. On unsaved changes asks 'Save first?' (Save and triage / Cancel): Save and triage saves,
 * then triages; Cancel does nothing. A saved task triages straight away. `prompt` is injectable for tests.
 * Returns true when a triage was started.
 */
export async function requestTriage({ dirty, onSave, onTriage, prompt = ask }) {
  if (dirty) {
    const ok = await prompt({ title: 'Save first?', body: 'The task has unsaved changes. Triage reads the saved text.', confirm: 'Save and triage', cancel: 'Cancel' });
    if (!ok) return false;
    await onSave();
  }
  await onTriage();
  return true;
}

/**
 * The Triage section body: verdict pill, risk tag, reasons, triaged time, Triage again; when stale a banner,
 * and the Pool actions (Add to pool disabled with a warning, plus 'Add anyway'). Stays editable in tracker projects.
 * Returns the element with `update(next)` to redraw and `stale`.
 */
export function TriageCard({ triage = null, textChangedAt, text, dirty = false, onTriage, onSave, onAddToPool, onAddAnyway, prompt, onStale } = {}) {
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
        h('span', { class: 'chip te-verdict ' + (ready ? 'ok' : 'warn') }, t.verdict),
        t.risk ? h('span', { class: 'te-risk' }, `risk: ${t.risk}`) : null,
        t.triagedAt ? h('span', { class: 'te-triaged-at' }, `triaged ${ago(t.triagedAt)}`) : null));
      const reasons = h('ul', { class: 'te-reasons' });
      for (const r of t.reasons || []) reasons.append(h('li', {}, r));
      el.append(reasons);
      const signedOut = (t.reasons || []).find(isNotSignedInText);
      if (signedOut) el.append(notSignedInBanner(signedOut));
    } else {
      el.append(h('p', { class: 'te-triage-empty' }, 'Not triaged yet'));
    }
    el.append(h('button', { type: 'button', class: 'sm te-triage-again',
      onclick: () => requestTriage({ dirty: state.dirty, onSave, onTriage, prompt }) }, t ? 'Triage again' : 'Triage'));
    const pool = h('div', { class: 'te-pool-actions' },
      h('button', { type: 'button', class: 'primary sm te-add-pool', disabled: stale, onclick: () => onAddToPool && onAddToPool() }, 'Add to pool'));
    if (stale) {
      pool.append(h('span', { class: 'te-pool-warn', role: 'alert' }, 'Triage is stale: run it again before adding to the pool.'),
        h('button', { type: 'button', class: 'sm te-add-anyway', onclick: () => onAddAnyway && onAddAnyway() }, 'Add anyway'));
    }
    el.append(pool);
  };

  el.update = next => { Object.assign(state, next); draw(); };
  draw();
  return el;
}
