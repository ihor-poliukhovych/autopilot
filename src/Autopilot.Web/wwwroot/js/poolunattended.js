import { get, post, del } from './api.js';
import { h, clear, put as place, toast, badge, field, ask } from './dom.js';
import { overrides } from './poolstatus.js';
import { initialDraft, buildChange, isDirty, MIN_SELF_CHECK } from './poolsettingsdraft.js';

const base = key => `/projects/${encodeURIComponent(key)}/pool`;

const DAYS = [['mon', 'Mon'], ['tue', 'Tue'], ['wed', 'Wed'], ['thu', 'Thu'], ['fri', 'Fri'], ['sat', 'Sat'], ['sun', 'Sun']];

/**
 * The part of the Pool page for unattended runs: the settings panel (agents at once, the unattended switch, the
 * budget, the integration branch, the scheduled run). The parked, answered and master-decision tables are gone from
 * the Pool page: their actions are in the Inbox and on the Needs you page. The fields are a draft that
 * Save in the dialog sends (`collect()`); `reload` is only for the schedule block, whose "Review and schedule" and
 * "Cancel the run" act at once (they are not part of Save) and redraw the page behind the dialog.
 */
export async function render({ key, reload, onChange = () => {}, onSubmit = () => {} }) {
  const holder = h('div', { class: 'stack' });
  const [status, schedule] = await Promise.all([get(`${base(key)}/status`), get(`${base(key)}/schedule`)]);
  const s = status.settings;
  // The dialog edits this draft; nothing is sent until Save. `collect()` says what Save would send.
  const draft = initialDraft(s);
  const stage = patch => { Object.assign(draft, patch); onChange(); };
  paint(holder, key, status, schedule, reload, draft, stage, onSubmit);
  return { element: holder, collect: () => buildChange(s, draft), dirty: () => isDirty(s, draft) };
}

function paint(holder, key, status, schedule, reload, draft, stage, onSubmit) {
  clear(holder);
  const s = status.settings;
  place(holder, h('section', { class: 'card', 'data-part': 'pool-selfcheck-settings' }, selfCheckField(draft, stage, onSubmit), noCommitField(draft, stage, onSubmit)), settingsPanel(key, s, status, schedule, draft, stage, reload, onSubmit));
}

/** pool.selfCheckMinutes, next to the Autopilot mode switch. It is part of the dialog's draft and goes with Save. */
function selfCheckField(draft, stage, onSubmit) {
  const input = h('input', { id: 'set-selfcheck', type: 'number', inputmode: 'numeric', min: MIN_SELF_CHECK, max: 1440, step: 1, class: 'pool-num', 'aria-describedby': 'set-selfcheck-hint' });
  input.value = draft.selfCheckMinutes;
  input.addEventListener('input', () => stage({ selfCheckMinutes: input.value }));
  input.addEventListener('keydown', ev => { if (ev.key === 'Enter') onSubmit(); });
  return setting('set-selfcheck', 'Self-check every (minutes)', 'While Autopilot mode is on, the pool checks itself on this timer and writes what it found to the pool events. Off when Autopilot mode is off.', input);
}

/** pool.taskSignalNoCommitHours, under the self-check timer: the self-check writes the task signals. */
function noCommitField(draft, stage, onSubmit) {
  const input = h('input', { id: 'set-nocommit', type: 'number', inputmode: 'numeric', min: 1, max: 168, step: 1, class: 'pool-num', 'aria-describedby': 'set-nocommit-hint' });
  input.value = draft.taskSignalNoCommitHours;
  input.addEventListener('input', () => stage({ taskSignalNoCommitHours: input.value }));
  input.addEventListener('keydown', ev => { if (ev.key === 'Enter') onSubmit(); });
  return setting('set-nocommit', 'Task signal after hours without a commit', 'A running task with no new commit for this long gets a task signal. Task signals are written with Autopilot mode on or off.', input);
}

/** One settings row: the label (and a short hint) on the left, the control on the right. */
function setting(id, label, hint, control, overridden = false) {
  return h('div', { class: 'pool-set' },
    h('div', { class: 'what' },
      h('label', { for: id, id: id + '-label' },
        overridden ? h('span', { class: 'pool-ov', role: 'img', 'aria-label': 'Changed from the project default' }) : null, label),
      hint ? h('p', { class: 'hint', id: id + '-hint' }, hint) : null),
    h('div', { class: 'control' }, control));
}

/** The settings panel: single-line rows. On a phone it is a closed details element under the queue. */
function settingsPanel(key, s, status, schedule, draft, stage, reload, onSubmit) {
  // A value counts as changed only where the API sends the project default next to it.
  const changed = overrides(s);
  const defaults = s.defaults ?? {};
  const isChanged = name => Object.hasOwn(changed, name);
  const defaultHint = (name, unit = '') => (isChanged(name) ? `Project default: ${defaults[name]}${unit}` : null);
  const changedCount = Object.keys(changed).length;

  const seg = h('div', { class: 'pool-seg', role: 'radiogroup', id: 'set-concurrency', 'aria-labelledby': 'set-concurrency-label', 'aria-describedby': 'set-concurrency-hint' },
    Array.from({ length: s.maxConcurrency }, (_, i) => i + 1).map(n => h('label', { class: 'pool-seg-item' },
      h('input', { type: 'radio', name: 'set-concurrency', value: n, checked: n === s.concurrency, 'aria-label': `${n} at once`, onchange: () => stage({ concurrency: n }) }),
      h('span', { 'aria-hidden': 'true' }, String(n)))));

  const toggle = (id, on, change) => {
    const box = h('input', { id, type: 'checkbox', checked: on, role: 'switch', class: 'pool-switch', 'aria-describedby': id + '-hint', onchange: () => stage(change(box.checked)) });
    return h('span', { class: 'pool-switch-hit' }, box);
  };

  // A number field keeps its text in the draft; Save checks it and the dialog says what is not allowed.
  const number = (id, name, min, max, placeholder, unit) => {
    const input = h('input', { id, type: 'number', inputmode: 'numeric', min, max, step: 1, placeholder, class: 'pool-num', 'aria-describedby': id + '-hint' });
    input.value = draft[name];
    input.addEventListener('input', () => stage({ [name]: input.value }));
    input.addEventListener('keydown', ev => { if (ev.key === 'Enter') onSubmit(); });
    // Every number field has the same box; a unit is a suffix inside it, right aligned.
    return h('span', { class: 'pool-numbox' }, input, unit ? h('span', { class: 'pool-unit', 'aria-hidden': 'true' }, unit) : null);
  };
  const maxRuns = number('set-max-runs', 'maxAgentRuns', 1, 100000, 'none');
  const stopAt = number('set-stop-at', 'stopAtUsagePercent', 1, 100, '80', '%');

  // Overlap: when a task waits for a running one. One line per mode; the hot-file list is a textarea that saves when it changes.
  const overlapModes = [
    ['off', 'Never wait', 'Tasks run side by side. Before its gate each task takes in what the others merged and resolves conflicts itself.'],
    ['serial-list', 'Hot files only', 'Only tasks that both change a hot file wait for each other. For files that clash without a text conflict, such as numbered migrations.'],
    ['strict', 'Any shared path', 'A task waits when its Paths overlap with a running task. Few tasks run side by side.'],
  ];
  const overlapNow = draft.overlap;
  const hintOf = mode => (overlapModes.find(([value]) => value === mode) ?? overlapModes[0])[2];
  const overlapSelect = h('select', { id: 'set-overlap', 'aria-describedby': 'set-overlap-hint', onchange: () => {
    stage({ overlap: overlapSelect.value });
    // The dialog stays open, so the hint and the hot-files row follow the choice at once.
    overlapRow.querySelector('#set-overlap-hint').textContent = hintOf(overlapSelect.value);
    hotRow.hidden = overlapSelect.value !== 'serial-list';
  } }, overlapModes.map(([value, text]) => h('option', { value, selected: value === overlapNow }, text)));
  const serialText = h('textarea', { id: 'set-serial-paths', rows: 5, class: 'pool-paths', 'aria-describedby': 'set-serial-paths-hint', spellcheck: 'false' });
  serialText.value = draft.serialPaths;
  serialText.addEventListener('input', () => stage({ serialPaths: serialText.value }));
  const overlapRow = setting('set-overlap', 'Tasks that share files', hintOf(overlapNow), overlapSelect);
  const hotRow = setting('set-serial-paths', 'Hot files', 'One path per line. Tasks that both name one of these (a file, or its folder) wait for each other. Broad globs such as src/** and paths under tests/ never count.', serialText);
  hotRow.hidden = overlapNow !== 'serial-list';

  const i = status.integration;
  const integrationHint = !i.enabled
    ? `Off: each task PR goes straight to ${i.baseBranch}.`
    : i.branch ? [h('code', {}, i.branch), ` collects the tasks. One final ${i.draft === false ? '' : 'draft '}PR into ${i.baseBranch}.`]
      : `Task PRs go to a new branch from ${i.baseBranch}. One final ${i.draft === false ? '' : 'draft '}PR, merged by a person.`;

  // "Review and schedule" and "Cancel the run" act at once. Repaint only the schedule row and form from the new state,
  // so the draft values in the other fields stay, then redraw the card behind the dialog.
  let sched = scheduleBlock(key, s, schedule, repaintSchedule);
  async function repaintSchedule() {
    const next = await get(`${base(key)}/schedule`);
    const wasOpen = !sched.form.hidden;
    const fresh = scheduleBlock(key, s, next, repaintSchedule);
    fresh.form.hidden = !wasOpen;
    const opener = fresh.row.querySelector('button');
    opener.setAttribute('aria-expanded', String(wasOpen));
    sched.row.replaceWith(fresh.row);
    sched.form.replaceWith(fresh.form);
    sched = fresh;
    opener.focus();
    await reload();
  }
  return h('details', { class: 'card pool-panel', open: true, 'data-part': 'pool-settings' },
    h('summary', { class: 'pool-panel-head' },
      h('span', { class: 'pool-panel-title' },
        h('h2', {}, 'Pool settings'),
        h('span', { class: 'hint' }, changedCount ? `${changedCount} changed from the project defaults` : 'A change applies to the next task. Working agents finish first.')),
      changedCount ? h('span', { class: 'pool-pill' }, h('span', { class: 'pool-ov' }), `${changedCount} changed`) : null,
      h('span', { class: 'pool-chev', 'aria-hidden': 'true' })),
    h('div', { class: 'pool-sets' },
      setting('set-concurrency', 'Agents at once', defaultHint('concurrency') ?? `Up to ${s.maxConcurrency}`, seg, isChanged('concurrency')),
      overlapRow,
      hotRow,
      setting('set-unattended', 'Run without a person', defaultHint('unattended') ?? `Questions about ${s.alwaysAsk.join(', ')} always wait for you.`, toggle('set-unattended', s.unattended, v => ({ unattended: v })), isChanged('unattended')),
      setting('set-master', 'Pool master', 'Answers questions when running without a person.', toggle('set-master', s.masterEnabled, v => ({ masterEnabled: v }))),
      setting('set-max-runs', 'Most agent runs per day', defaultHint('maxAgentRuns') ?? 'Empty means no limit.', maxRuns, isChanged('maxAgentRuns')),
      setting('set-stop-at', 'Stop at usage limit', 'Not active: no usage source is connected, so this stops nothing. ' + (defaultHint('stopAtUsagePercent', '%') ?? ''),
        stopAt, isChanged('stopAtUsagePercent')),
      setting('set-integration', 'Integration branch', integrationHint, toggle('set-integration', s.integrationEnabled, v => ({ integrationEnabled: v }))),
      sched.row),
    sched.form);
}

/** The schedule row (state and a button) and the form it opens below the rows. */
export function scheduleBlock(key, s, schedule, reload) {
  const now = new Date();
  const pad = n => String(n).padStart(2, '0');
  const today = `${now.getFullYear()}-${pad(now.getMonth() + 1)}-${pad(now.getDate())}`;
  const date = h('input', { type: 'date', value: today, required: true });
  const time = h('input', { type: 'time', value: '02:00', required: true });
  const repeat = h('select', {}, [['none', 'Once'], ['daily', 'Every day'], ['weekdays', 'Weekdays'], ['days', 'On chosen days']].map(([v, t]) => h('option', { value: v }, t)));
  const days = DAYS.map(([v, t]) => ({ v, box: h('input', { type: 'checkbox', value: v }), t }));
  const dayRow = h('div', { class: 'pool-sched-days', hidden: true }, days.map(d => h('label', { class: 'row' }, d.box, d.t)));
  repeat.addEventListener('change', () => { dayRow.hidden = repeat.value !== 'days'; });
  const until = h('input', { type: 'time' });
  const limit = h('input', { type: 'number', min: 1, step: 1, placeholder: 'all' });
  const unattended = h('input', { type: 'checkbox', checked: s.unattended });
  const zone = Intl.DateTimeFormat().resolvedOptions().timeZone;

  const body = () => {
    const chosen = days.filter(d => d.box.checked).map(d => d.v);
    const rep = repeat.value === 'days' ? chosen.join(',') : repeat.value;
    return {
      at: `${date.value} ${time.value}`,
      repeat: rep || null,
      until: until.value || null,
      limit: limit.value ? Number(limit.value) : null,
      unattended: unattended.checked,
    };
  };

  const cancelRun = () => h('button', { type: 'button', class: 'danger sm', onclick: async () => {
    const ok = await ask({ title: 'Cancel the scheduled run?', confirm: 'Cancel it', danger: true, body: h('p', {}, 'The job is removed from the system scheduler.') });
    if (!ok) return;
    try { const r = await del(`${base(key)}/schedule`); toast('Cancelled.'); if (r && r.note) toast(r.note, true); await reload(); } catch (e) { toast(e.message, true); }
  } }, 'Cancel the run');
  const form = h('div', { class: 'pool-sched', id: 'pool-schedule-form', hidden: true },
    schedule.set ? scheduleDetails(schedule, cancelRun) : null,
    h('div', { class: 'pool-sched-grid' },
      field('Date', date), field(`Time (${zone})`, time), field('Repeat', repeat), field('Stop starting tasks at (optional)', until),
      field('Most tasks (optional)', limit),
      h('label', { class: 'field' }, h('span', { class: 'lbl' }, 'Questions'), h('span', { class: 'pool-sched-check' }, unattended, h('span', {}, 'Run without a person')))),
    dayRow,
    h('p', { class: 'hint' }, 'It runs on this computer, as your user. Results are drafts; nothing is merged.'),
    h('div', { class: 'pool-sched-actions' }, h('button', { type: 'button', class: 'primary', onclick: async () => {
      try {
        const plan = await post(`${base(key)}/schedule/plan`, body());
        const ok = await ask({
          title: 'Install this scheduled run?', confirm: 'Install',
          body: [
            h('p', { class: 'prewrap small' }, plan.summary),
            h('p', { class: 'muted small' }, `Times are in ${plan.timeZone}. It runs on this computer, as your user. A run missed because the computer was off starts at the next sign-in while its stop time has not passed. Results are drafts; nothing is merged into the base branch.`),
          ],
        });
        if (!ok) return;
        const result = await post(`${base(key)}/schedule`, { ...body(), confirmed: true });
        toast('Scheduled.'); if (result.note) toast(result.note, true);
        await reload();
      } catch (e) { toast(e.message, true); }
    } }, 'Review and schedule'),
      h('button', { type: 'button', class: 'secondary', onclick: () => closeForm() }, 'Cancel')));

  const closeForm = () => { form.hidden = true; open.setAttribute('aria-expanded', 'false'); open.focus(); };
  const open = h('button', { type: 'button', class: 'sm', 'aria-expanded': 'false', 'aria-controls': 'pool-schedule-form',
    onclick: () => { form.hidden = !form.hidden; open.setAttribute('aria-expanded', String(!form.hidden)); } }, schedule.set ? 'Change…' : 'Set…');
  const row = h('div', { class: 'pool-set' },
    h('div', { class: 'what' }, h('label', { id: 'set-schedule-label' }, 'Schedule'), h('p', { class: 'hint', id: 'set-schedule-hint' }, scheduleSummaryText(schedule))),
    h('div', { class: 'control' }, open));
  return { row, form };
}

/** The one-line summary in the Schedule row: 'Not scheduled' or e.g. 'Every day 02:00, stops starting at 06:00'. */
export function scheduleSummaryText(schedule) {
  if (!schedule.set) return 'Not scheduled';
  const p = schedule.plan;
  const when = String(p.when ?? '');
  return `${when.charAt(0).toUpperCase()}${when.slice(1)}${p.until ? `, stops starting at ${p.until}` : ''}`;
}

/** Inside the open form, when a run is set: what is installed and the button that removes it. */
function scheduleDetails(s, cancelRun) {
  const p = s.plan;
  return h('div', { class: 'pool-sched-now' },
    h('p', { class: 'hint' }, `${p.limit ? `At most ${p.limit} tasks. ` : ''}${p.unattended ? 'Without a person. ' : ''}`,
      s.next ? `Next: ${new Date(s.next).toLocaleString()}. ` : 'No later run. ',
      s.unknown ? badge(`unknown: ${s.unknown}`, 'warn')
        : s.installedInOs ? badge('installed', 'ok') : badge('missing in the system scheduler: schedule it again', 'warn')),
    cancelRun());
}
