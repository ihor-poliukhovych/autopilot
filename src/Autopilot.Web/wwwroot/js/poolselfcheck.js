// The self-check of Autopilot mode on the Pool page: one compact line for the live block, and a banner only for a
// problem. No DOM here, so the texts can be tested on their own.

const minutes = ms => Math.max(0, Math.round(ms / 60000));
const sentence = text => (text ? text.charAt(0).toUpperCase() + text.slice(1) + (text.endsWith('.') ? '' : '.') : null);

/** "Self-check 5 min ago: ok. Next in 15 min." Null while Autopilot mode is off. */
export function selfCheckLine(status, now = new Date()) {
  const sc = status?.selfCheck;
  if (!sc) return null;
  if (!sc.last) return `Self-check every ${sc.intervalMinutes} min: none yet.`;
  const ago = minutes(now - new Date(sc.last.at));
  const verdict = sc.last.verdict === 'ok' || !sc.last.reason ? sc.last.verdict : `${sc.last.verdict}, ${sc.last.reason}`;
  const next = sc.stale
    ? 'No check since then: the pool may not be running.'
    : `Next in ${minutes(new Date(sc.nextAt) - now)} min.`;
  return `Self-check ${ago} min ago: ${verdict}. ${next}`;
}

/** The text of the Pool card's link to the task signals in the Inbox (#830); null when there is none. */
export function signalLinkText(status) {
  const n = status?.inboxSignals ?? 0;
  return n > 0 ? `${n} ${n === 1 ? 'signal' : 'signals'} in the Inbox` : null;
}

const SIGNAL_WORDS = {
  'same-finding': 'the same finding is open again on an unchanged head',
  'gate-without-approve': 'the gate started without an approve of the reviewer',
  'no-commit': 'no new commit for hours',
  'budget-half': 'more than half of the budget is used and no gate passed',
};

const agoText = ms => { const m = minutes(ms); return m < 90 ? `${m} min ago` : `${Math.round(m / 60)} h ago`; };

/**
 * The task signals as small marks on the Pool rows (#858): { [taskId]: { count, title } }. A signal that repeats for the
 * same task counts once, with its newest time; the title lists them newest first ("no new commit for hours · 2 h ago").
 */
export function taskSignalMarks(status, now = new Date()) {
  const newest = new Map();
  for (const s of status?.taskSignals ?? []) {
    const key = `${s.taskId}|${s.kind}`;
    const was = newest.get(key);
    if (!was || new Date(s.at) > new Date(was.at)) newest.set(key, s);
  }
  const lines = {};
  for (const s of [...newest.values()].sort((a, b) => new Date(b.at) - new Date(a.at))) {
    (lines[String(s.taskId)] ??= []).push(`${SIGNAL_WORDS[s.kind] ?? s.kind} · ${agoText(now - new Date(s.at))}`);
  }
  return Object.fromEntries(Object.entries(lines).map(([id, list]) => [id, { count: list.length, title: list.join('\n') }]));
}

/** The banner of a problem: { reason, action }. Null for ok, a warning, no check yet or the mode off. */
export function selfCheckBanner(status) {
  const last = status?.selfCheck?.last;
  if (!last || last.verdict !== 'problem') return null;
  return { reason: sentence(last.reason) ?? 'The self-check found a problem.', action: sentence(last.action), at: last.at };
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
