// Pure helpers of the Automations page (task 585). No imports, so Node tests can load it.

export const DAYS = ['mon', 'tue', 'wed', 'thu', 'fri', 'sat', 'sun'];
export const DAY_LABELS = { mon: 'Mo', tue: 'Tu', wed: 'We', thu: 'Th', fri: 'Fr', sat: 'Sa', sun: 'Su' };

/** The class of one small bar of the "last 7" strip: green done, red failed, amber stopped, grey none. */
export function barClass(state) {
  switch (state) {
    case 'done': return '';
    case 'failed': return 'f';
    case 'stopped': return 's';
    case 'running': return 'r';
    default: return 'n';
  }
}

/** The tab's column titles, in order. */
export const COLUMNS = ['Name', 'When', 'Next run', 'Last run', 'Last 7', 'On'];

/** The state chip kind of a run: ok (done), bad (failed or stopped), run (running). */
export function chipKind(run) {
  if (!run) return '';
  if (run.state === 'running') return 'run';
  return run.needsLook ? 'bad' : 'ok';
}

/** "$0.42", or "—" when there is no cost. */
export function costText(cost) {
  return cost === null || cost === undefined ? '—' : '$' + Number(cost).toFixed(2);
}

const pad = n => String(n).padStart(2, '0');
const WEEKDAYS = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat'];
const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
const dayStart = d => new Date(d.getFullYear(), d.getMonth(), d.getDate()).getTime();

/** A moment in short words: "today 08:30", "tomorrow 03:00", "Fri 09:42" (past week), "Mon 7 Dec 08:00" (later). */
export function whenShort(iso, now = new Date()) {
  if (!iso) return '—';
  const d = new Date(iso);
  const time = `${pad(d.getHours())}:${pad(d.getMinutes())}`;
  const days = Math.round((dayStart(d) - dayStart(now)) / 86400000);
  if (days === 0) return `today ${time}`;
  if (days === 1) return `tomorrow ${time}`;
  if (days < 0 && days > -7) return `${WEEKDAYS[d.getDay()]} ${time}`;
  return `${WEEKDAYS[d.getDay()]} ${d.getDate()} ${MONTHS[d.getMonth()]} ${time}`;
}

/** How long a run took or has been running: "4 min", "under 1 min". */
export function durationText(run, now = Date.now()) {
  if (!run) return '';
  const end = run.finishedAt ? new Date(run.finishedAt).getTime() : now;
  const minutes = Math.round((end - new Date(run.startedAt).getTime()) / 60000);
  return minutes < 1 ? 'under 1 min' : `${minutes} min`;
}

/** The "last run" cell: the chip text and the small text next to it. */
export function lastRunText(run, now = new Date()) {
  if (!run) return { chip: null, small: 'never run' };
  if (run.state === 'running') return { chip: `running ${durationText(run, now.getTime())}`, small: '' };
  const chip = run.state === 'done' && run.needsLook ? 'stopped' : run.state;
  return { chip, small: `${whenShort(run.startedAt, now)} · ${costText(run.costUsd)}` };
}

/** Rows of the table in the order the server sent them; the server puts rows needing a look first, then by next run. */
export function chips(list) {
  const rows = list?.schedules || [];
  return { on: rows.filter(s => s.enabled).length, off: rows.filter(s => !s.enabled).length, needsLook: rows.filter(s => s.needsLook).length };
}

/** The filter of the head (#859): all, on, off, or the rows that need a look. */
export const FILTERS = [['all', 'All'], ['on', 'On'], ['off', 'Off'], ['look', 'Need a look']];

/** The rows one filter shows, in the order the server sent them. */
export function filterRows(rows, filter) {
  const list = rows || [];
  switch (filter) {
    case 'on': return list.filter(s => s.enabled);
    case 'off': return list.filter(s => !s.enabled);
    case 'look': return list.filter(s => s.needsLook);
    default: return list;
  }
}

/** The page reads itself every 10 s only while a run is running. */
export function anyRunning(list) {
  return (list?.schedules || []).some(s => s.running);
}

/** The Trigger choice of the form: a schedule, once, or on an event. */
export const TRIGGERS = [['schedule', 'On a schedule'], ['once', 'Once'], ['event', 'On an event']];

/** The events an automation can wait for; the label field shows only for the first. */
export const EVENT_KINDS = [
  ['task-labelled', 'a task gets a label'],
  ['pool-run-finished', 'a pool run finishes'],
  ['task-run-failed', 'a task\'s run fails'],
];

/** The trigger of a stored schedule: the server's word, or worked out from the repeat. */
export function triggerOf(s) {
  if (s?.trigger) return s.trigger;
  if (s?.eventKind) return 'event';
  return s?.repeat === 'none' ? 'once' : 'schedule';
}

/** Templates the empty state and "New schedule" offer. A template only fills the form; the person edits and saves. */
export const TEMPLATES = [
  { key: 'nightly-docs', label: 'Nightly docs cleanup', name: 'Nightly docs cleanup', repeat: 'daily', at: '03:00',
    prompt: 'Read the documentation of this repository (README, docs/) and fix what is out of date or wrong against the code: renamed files, commands that no longer exist, broken links. Change only documentation. Finish with a short list of what you changed, or say that nothing needed a change.' },
  { key: 'daily-exceptions', label: 'Daily exception check', name: 'Daily exception check', repeat: 'daily', at: '08:30',
    prompt: 'Check the exceptions and errors of this project from the last 24 hours (logs, the error tracker, or the sources named in the project docs). Group them by cause and say which are new. If something needs a person, start your answer with the word "blocked" and say what.' },
  { key: 'weekly-report', label: 'Weekly report of pool results and usage', name: 'Weekly pool report', repeat: 'mon', at: '08:00',
    prompt: 'Write a short report of the last 7 days of the Autopilot pool in this project: tasks merged, parked or failed, the cost of the runs, and the usage. Read the pool report files and the workspace logs. Put the report in the final answer.' },
  // The same text as docs/schedules/stale-task-triage.md.
  { key: 'stale-tasks', label: 'Stale task triage', name: 'Stale task triage', repeat: 'mon', at: '09:00', model: 'claude-sonnet-5-5', timeLimitMinutes: 20,
    prompt: 'List the open tasks of the project dev-autopilot that were not updated for 14 days and are not in the pool. Read them with these commands only, exactly as written: autopilot task list --project dev-autopilot, then autopilot task show <number> --project dev-autopilot for each task you need to look at (replace <number> with the task number), and autopilot pool status --project dev-autopilot to see which tasks are in the pool. Use no pipes, no chaining and no other command. You may not change any task: this run only reads. Skip every task that was updated in the last 14 days, every task in the pool, and every task that is not open. For each task that is left, write one line with its number, its title, the date of its last change, and one suggestion: keep, close or split, followed by one line saying why. If no task is left, say so in one line.' },
  { key: 'close-merged', label: 'Close merged tasks', name: 'Close merged tasks', repeat: 'daily', at: '07:30',
    prompt: 'Run the command autopilot task close-merged --project <key> --yes (replace <key> with the key of this project; no quotes, pipes or dollar signs). Then report the tasks it closed, one line each with the number and the title, or say in one line that nothing was closed. If the command fails, start your answer with the word "blocked" and say what failed.' },
  // The same text as docs/schedules/pool-run-report.md. An event template names no repeat or time.
  { key: 'pool-run-report', label: 'Pool run report', name: 'Pool run report', eventKind: 'pool-run-finished', model: 'claude-sonnet-5-5', timeLimitMinutes: 15,
    prompt: 'Write a short report of the Autopilot pool run that just finished in the project dev-autopilot. Read it with these three commands only, exactly as written: autopilot pool status --project dev-autopilot, then autopilot runs --project dev-autopilot, then autopilot task list --project dev-autopilot. Use no pipes, no chaining and no other command. The report lists the tasks merged, the tasks parked and the tasks failed in that run, each with its number and title, then the cost of the run, then what waits for a person. If something waits for a person, the first line of your answer must start with the word blocked and say what waits. Otherwise start with a plain summary line. Keep the report short.' },
  // The same text as docs/schedules/github-intake.md.
  { key: 'github-intake', label: 'GitHub intake', name: 'GitHub intake', repeat: 'weekdays', at: '08:00', model: 'claude-sonnet-5-5', timeLimitMinutes: 10,
    prompt: 'Run the command autopilot intake github --project dev-autopilot (no quotes, pipes or chaining). Then report each issue that became a task, one line each with the number and the title, or say in one line that nothing was new. If the command fails, start your answer with the word "blocked" and say what failed.' },
];

/** The body of the form when a template is picked: only fields the template names. */
export function templateFill(key) {
  const t = TEMPLATES.find(x => x.key === key);
  if (!t) return null;
  const fill = { name: t.name, prompt: t.prompt };
  for (const k of ['repeat', 'at', 'eventKind', 'model', 'timeLimitMinutes']) {
    if (t[k] !== undefined) fill[k] = t[k];
  }
  return fill;
}

/** The repeat the form chose: daily, weekdays, days such as "mon,wed", or none. */
export function repeatValue(mode, days) {
  if (mode === 'days') {
    const picked = DAYS.filter(d => (days || []).includes(d));
    return picked.length ? picked.join(',') : 'mon';
  }
  return mode;
}

/** The form's mode and picked days from a stored repeat. */
export function repeatMode(repeat) {
  if (repeat === 'daily' || repeat === 'weekdays' || repeat === 'none') return { mode: repeat, days: repeat === 'daily' ? [...DAYS] : repeat === 'weekdays' ? DAYS.slice(0, 5) : [] };
  return { mode: 'days', days: String(repeat || '').split(',').filter(Boolean) };
}

/** First line of a text, cut to a length. */
export function firstLine(text, max = 120) {
  const line = String(text || '').split(/\r?\n/).map(l => l.trim()).find(Boolean) || '';
  return line.length > max ? line.slice(0, max - 1) + '…' : line;
}

/** Splits a folder list typed one per line. */
export function folderList(text) {
  return String(text || '').split(/\r?\n/).map(l => l.trim()).filter(Boolean);
}

/** The class of one bar of a Claude app task's runs strip: succeeded green, running blue, anything else red (needs a look). */
export function mirrorBarClass(run) {
  if (!run) return 'n';
  if (run.needsLook) return 'f';
  return String(run.status || '').toLowerCase() === 'running' ? 'r' : '';
}

/** The note above the Claude app list: when the export was made, and that it is old. Empty when there is nothing to say. */
export function mirrorNote(claudeApp, now = new Date()) {
  if (!claudeApp || !claudeApp.exportedAt) return '';
  const from = claudeApp.exportedAtFromFile ? 'the export file was last changed' : 'exported';
  const when = whenShort(claudeApp.exportedAt, now);
  return claudeApp.stale
    ? `This export is more than 2 days old (${from} ${when}), so what is shown may be out of date.`
    : `${from[0].toUpperCase()}${from.slice(1)} ${when}.`;
}
