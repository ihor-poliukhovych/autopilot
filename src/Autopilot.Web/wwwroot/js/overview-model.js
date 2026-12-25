// The words of the home cards, from one card of GET /api/overview. Pure: no DOM, no requests.

const plural = (n, one, many) => `${n} ${n === 1 ? one : many}`;

/** The line above the cards: "7 things wait for you. 2 pools work on 4 tasks, 28 more tasks wait." */
export function summaryLine(totals) {
  const t = totals || {};
  const need = t.need || 0;
  const parts = [need ? `${plural(need, 'thing waits', 'things wait')} for you.` : 'Nothing waits for you.'];
  if (t.runningPools) {
    const more = t.waiting ? `, ${plural(t.waiting, 'more task waits', 'more tasks wait')}` : '';
    parts.push(`${plural(t.runningPools, 'pool works', 'pools work')} on ${plural(t.inWork, 'task', 'tasks')}${more}.`);
  } else parts.push('No pool runs.');
  return parts.join(' ');
}

const DAY_MONTH = new Intl.DateTimeFormat('en-GB', { day: 'numeric', month: 'short' });

/** "Last run 20 Dec", "Last run today 01:00", "Never run". */
export function lastRunText(iso, now = new Date()) {
  if (!iso) return 'Never run';
  const at = new Date(iso);
  if (Number.isNaN(at.getTime())) return 'Never run';
  if (at.toDateString() === now.toDateString()) return `Last run today ${String(at.getHours()).padStart(2, '0')}:${String(at.getMinutes()).padStart(2, '0')}`;
  return `Last run ${DAY_MONTH.format(at)}`;
}

/** How long ago the numbers were read: "5 s", "2 min". */
export function updatedText(iso, now = Date.now()) {
  const s = Math.max(0, Math.round((now - new Date(iso).getTime()) / 1000));
  return s < 60 ? `${s} s ago` : `${Math.floor(s / 60)} min ago`;
}

/** The tone of the state pill: running green, paused by you amber, the rest grey. */
export const stateTone = state => (state === 'Running' || state === 'All done' ? 'ok' : state === 'Paused by you' ? 'warn' : '');

/** The pool numbers in the order of the cards. */
export function poolNumbers(pool) {
  return [
    { key: 'in-work', label: 'in work', value: pool.inWork },
    { key: 'waiting', label: 'waiting', value: pool.waiting },
    { key: 'on-hold', label: 'on hold', value: pool.onHold, hot: pool.onHold > 0 },
    { key: 'ready', label: 'ready to merge', value: pool.readyToMerge },
  ];
}

/** True when a small card shows its pool numbers: only when one of them is not zero. */
export const hasPoolNumbers = pool => !!pool && (pool.inWork || pool.waiting || pool.onHold || pool.readyToMerge) > 0;

/** "and 2 more" for the Inbox items a card does not list; null when all are listed. */
export function moreText(card) {
  const rest = (card.needCount || 0) - (card.needs?.length || 0);
  return rest > 0 ? `and ${rest} more` : null;
}
