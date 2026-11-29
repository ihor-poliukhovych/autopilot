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

/** The banner of a problem: { reason, action }. Null for ok, a warning, no check yet or the mode off. */
export function selfCheckBanner(status) {
  const last = status?.selfCheck?.last;
  if (!last || last.verdict !== 'problem') return null;
  return { reason: sentence(last.reason) ?? 'The self-check found a problem.', action: sentence(last.action), at: last.at };
}
