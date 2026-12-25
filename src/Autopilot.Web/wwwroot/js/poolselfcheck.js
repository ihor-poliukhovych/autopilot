// The self-check of Autopilot mode on the Pool page: one compact line for the live block, and a banner only for a
// problem or a warning with an action. No DOM here, so the texts can be tested on their own.

import { pipelineHref, pipelineTaskHref } from './pipelinelink.js';

const minutes = ms => Math.max(0, Math.round(ms / 60000));
const sentence = text => (text ? text.charAt(0).toUpperCase() + text.slice(1) + (text.endsWith('.') ? '' : '.') : null);

/** "Self-check 5 min ago: ok. Next in 15 min." Null while Autopilot mode is off. */
export function selfCheckLine(status, now = new Date()) {
  const sc = status?.selfCheck;
  if (!sc) return null;
  // No run and an empty queue: nothing is expected to run, so an old verdict is not repeated and nothing looks down (#524).
  if (sc.idle) return 'The pool is idle: no run, empty queue. The self-check runs again with the next run.';
  if (!sc.last) return `Self-check every ${sc.intervalMinutes} min: none yet.`;
  const ago = minutes(now - new Date(sc.last.at));
  // The reason of an old check ("no merge for 6 h") is frozen at its time, so it is not repeated.
  const old = outdated(sc, now);
  const verdict = sc.last.verdict === 'ok' || !sc.last.reason || old ? sc.last.verdict : `${sc.last.verdict}, ${sc.last.reason}`;
  const next = sc.stale
    ? 'No check since then: the pool may not be running.'
    : old ? 'Waiting for the next check.' : `Next in ${minutes(new Date(sc.nextAt) - now)} min.`;
  return `Self-check ${ago} min ago: ${verdict}. ${next}`;
}

/** The text of the Pool card's link to the task signals in the Inbox (#830); null when there is none. */
export function signalLinkText(status) {
  const n = status?.inboxSignals ?? 0;
  return n > 0 ? `${n} ${n === 1 ? 'signal' : 'signals'} in the Inbox` : null;
}

/** True when the latest check says nothing about now: the server calls it stale, or it is older than two intervals (#493). */
export function outdated(sc, now = new Date()) {
  return !!sc.stale || now - new Date(sc.last.at) > 2 * sc.intervalMinutes * 60000;
}

/** The banner of a problem: { reason, action }. Null for ok, a warning, an outdated check, no check yet or the mode off. */
export function selfCheckBanner(status, now = new Date(), key = '') {
  const last = status?.selfCheck?.last;
  if (!last || status.selfCheck.idle || last.verdict !== 'problem' || outdated(status.selfCheck, now)) return null;
  return { reason: sentence(last.reason) ?? 'The self-check found a problem.', action: sentence(last.action), target: selfCheckAction(key, last.target), at: last.at };
}

/**
 * The action a check names, from its target: { href, label } or null for a missing or unknown target.
 * Targets: task:<id>, pipeline, pipeline:running, settings:pool, settings:pool:maxCpuPercent, settings:pool:maxMemoryPercent.
 */
export function selfCheckAction(key, target) {
  if (!target) return null;
  const k = encodeURIComponent(key);
  const task = /^task:(.+)$/.exec(target);
  if (task) return { href: pipelineTaskHref(key, task[1]), label: `Open #${task[1]}` };
  switch (target) {
    case 'pipeline': return { href: `#/p/${k}/pipeline`, label: 'Open Pipeline' };
    case 'pipeline:running': return { href: pipelineHref(key, true), label: 'Open running tasks' };
    case 'settings:pool': return { href: `#/p/${k}/settings/pool`, label: 'Open Settings, Pool' };
    case 'settings:pool:maxCpuPercent': return { href: `#/p/${k}/settings/pool/maxCpuPercent`, label: 'Open Settings, CPU limit' };
    case 'settings:pool:maxMemoryPercent': return { href: `#/p/${k}/settings/pool/maxMemoryPercent`, label: 'Open Settings, memory limit' };
    default: return null;
  }
}

/**
 * The strip of a warning: { reason, action: { href, label }, at }. Null for ok, a problem, an outdated check, a hidden
 * idle pool, or a warning with no known target (the paused pool, an old line): those stay quiet in the meta row.
 */
export function selfCheckWarning(status, key, now = new Date()) {
  const last = status?.selfCheck?.last;
  if (!last || status.selfCheck.idle || last.verdict !== 'warning' || outdated(status.selfCheck, now)) return null;
  const action = selfCheckAction(key, last.target);
  return action ? { reason: sentence(last.reason) ?? 'The self-check found a warning.', action, at: last.at } : null;
}

// "Hide" on the self-check strip: the browser remembers the time of the hidden check per project, so the strip stays
// away for that check and comes back with the next one. The storage is passed in (localStorage on the page).
const hiddenKey = key => `autopilot:selfcheck-hidden:${key}`;

/** The time of the check a person hid in this browser, or null. */
export function hiddenCheckAt(storage, key) {
  try { return storage?.getItem(hiddenKey(key)) ?? null; } catch { return null; }
}

/** Remembers that the check of this time is hidden. */
export function hideCheck(storage, key, at) {
  try { storage?.setItem(hiddenKey(key), at); } catch { /* not remembered: storage is off in this browser */ }
}

/** True when the latest check is the one a person hid; a newer check shows again. */
export function selfCheckHidden(status, hiddenAt) {
  const at = status?.selfCheck?.last?.at;
  return !!at && at === hiddenAt;
}
