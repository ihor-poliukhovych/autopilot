// The self-check of Autopilot mode on the Pool page: one compact line for the live block, and a banner only for a
// problem or a warning with an action. No DOM here, so the texts can be tested on their own.

import { pipelineHref, pipelineTaskHref } from './pipelinelink.js';

const sentence = text => (text ? text.charAt(0).toUpperCase() + text.slice(1) + (text.endsWith('.') ? '' : '.') : null);

/** A span of time in steps, no "ago": "just now" under a minute, "5 min", "3 h", "5 days" (task 1257). Never "8356 min". */
function span(ms) {
  const m = Math.floor(Math.max(0, ms) / 60000);
  if (m < 1) return { now: true, text: 'just now' };
  if (m < 60) return { text: `${m} min` };
  const h = Math.floor(m / 60);
  if (h < 24) return { text: `${h} h` };
  const d = Math.floor(h / 24);
  return { text: `${d} ${d === 1 ? 'day' : 'days'}` };
}

/** "just now", "5 min ago", "3 h ago", "1 day ago", "5 days ago" from milliseconds. */
export function ageText(ms) {
  const s = span(ms);
  return s.now ? s.text : `${s.text} ago`;
}

/** The same steps for what is ahead: "next in 16 min", "2 h". Under a minute reads "less than 1 min". */
export function inText(ms) {
  const s = span(ms);
  return s.now ? 'less than 1 min' : s.text;
}

/**
 * The row "Last self-check" of Settings in effect (task 1257): { text, tone: 'quiet' | 'warn', verdict, next } or null while
 * Autopilot mode is off. next: the end of text that says when the next check comes (the page greys it), when it says so. stripped: the problem or warning is drawn as the strip at the top of the card, which carries the reason, so the
 * row only says the verdict. runStart: when the pool run started (a Date) or null. An old check right after a run started is
 * normal (the first check comes after one interval): quiet. Amber only when the run has lived longer than two intervals without one.
 */
export function selfCheckRow(status, { now = new Date(), stripped = false, runStart = null } = {}) {
  const sc = status?.selfCheck;
  if (!sc) return null;
  const verdict = sc.last?.verdict ?? 'none';
  const quiet = text => ({ text, tone: 'quiet', verdict });
  // No run and an empty queue: nothing is expected to run, so an old verdict is not repeated and nothing looks down (#524).
  if (sc.idle) return quiet('idle, runs again with the next run');
  if (!sc.last) return quiet(`none yet · every ${sc.intervalMinutes} min`);
  const age = ageText(now - new Date(sc.last.at));
  if (outdated(sc, now)) {
    const alive = status.busy === true || status.poolAlive === true;
    // Without a start time the server's own judgement counts: it calls a check stale only after two intervals of the run.
    const young = runStart ? now - runStart <= 2 * sc.intervalMinutes * 60000 : !sc.stale;
    if (alive && !young) return { text: `${age}, no check since`, tone: 'warn', verdict };
    if (!alive) return quiet(`${age}, ${sc.last.verdict}`);
    const soon = ' · next check soon';
    return { ...quiet(`${age}, ${sc.last.verdict}${soon}`), next: soon };
  }
  const ahead = sc.nextAt ? new Date(sc.nextAt) - now : 0;
  const next = ahead > 0 ? `next in ${inText(ahead)}` : 'next check soon';
  const tail = ` · ${next}`;
  if (sc.last.verdict === 'ok') return { ...quiet(`${age}, ok${tail}`), next: tail };
  if (stripped) return quiet(`${age}, ${sc.last.verdict}`);
  const reason = sc.last.reason ? `${sc.last.verdict}: ${sc.last.reason}` : sc.last.verdict;
  return { text: `${age}, ${reason}${tail}`, next: tail, tone: sc.last.verdict === 'warning' ? 'warn' : 'quiet', verdict };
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
export function selfCheckBanner(status, now = new Date()) {
  const last = status?.selfCheck?.last;
  if (!last || status.selfCheck.idle || last.verdict !== 'problem' || outdated(status.selfCheck, now)) return null;
  return { reason: sentence(last.reason) ?? 'The self-check found a problem.', action: sentence(last.action), target: last.target ?? null, at: last.at };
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
 * idle pool, or a warning with no known target (the paused pool, an old line): those stay in the Last self-check row.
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
