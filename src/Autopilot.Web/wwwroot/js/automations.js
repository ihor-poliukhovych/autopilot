// The Automations tab: a project's prompts that run on a schedule. Table on the left, detail panel on the right.
// The look is the shared base (look-base.md, D-088): Pool-style header, .panel list with the sort-head column row, .bt buttons.
import { get, post, put as putApi, del } from './api.js';
import { h, clear, put, toast, ask, emptyState, liveIndicator } from './dom.js';
import { btn, segmented } from './buttons.js';
import {
  COLUMNS, DAYS, DAY_LABELS, barClass, chipKind, costText, whenShort, durationText, lastRunText, chips, anyRunning,
  repeatValue, repeatMode, firstLine, folderList, TRIGGERS, EVENT_KINDS, TEMPLATES, templateFill, triggerOf, FILTERS, filterRows, mirrorBarClass, mirrorNote,
} from './automations-model.js';

const NEW = '+new';
const IMPORT = '+import';

export async function render({ view, key }) {
  const base = `/projects/${encodeURIComponent(key)}/schedules`;
  const root = h('div', { class: 'auto-page' });
  view.append(root);
  let list = null;
  let selected = null; // an id, NEW, or null
  let detail = null; // the full schedule of the open panel
  let stopped = false;
  let importList = [];
  let ticks = new Set();
  let draft = null; // a template's fields for the form of a new schedule
  let filter = 'all'; // the head's segmented filter: all, on, off or look

  const useTemplate = key => { draft = templateFill(key); open(NEW); };
  const templateButtons = () => h('div', { class: 'auto-templates', role: 'group', 'aria-label': 'Start from a template' },
    h('span', { class: 'hint' }, 'Start from a template:'),
    TEMPLATES.map(t => btn({ label: t.label, attrs: { 'data-template': t.key }, onclick: () => useTemplate(t.key) })));

  const live = liveIndicator({ every: 10, onRefresh: async () => {
    try { await load(); live.beat(true); } catch (e) { live.beat(false); throw e; }
  } });

  async function load() {
    list = await get(base);
    if (stopped) return;
    if (selected && selected !== NEW && selected !== IMPORT) {
      try { detail = await get(`${base}/${encodeURIComponent(selected)}`); } catch { selected = null; detail = null; }
    }
    draw();
    // The page reads itself every 10 s only while a run is running.
    if (anyRunning(list)) live.start(); else live.stop();
  }

  async function open(id) {
    selected = id;
    detail = id === NEW ? null : await get(`${base}/${encodeURIComponent(id)}`);
    draw();
  }

  async function act(work, message) {
    try { await work(); if (message) toast(message); } catch (e) { toast(e.message, true); }
    await load();
  }

  function draw() {
    const count = chips(list);
    const counts = { all: list.schedules.length, on: count.on, off: count.off, look: count.needsLook };
    // The counts are a filter: a click shows only those rows. "Need a look" is red while it has rows.
    const seg = segmented({
      label: 'Show automations', attrs: { 'data-part': 'auto-filter' },
      items: FILTERS.map(([value, text]) => ({ value, label: text, count: counts[value], hot: value === 'look' && counts.look > 0, on: value === filter })),
      onPick: value => { filter = value; draw(); },
    });
    const head = h('div', { class: 'auto-head' },
      h('div', { class: 'pool-state' }, h('h1', {}, 'Automations'), seg),
      h('div', { class: 'acts' },
        h('span', { class: 'hint' }, `${list.scheduler} · times are local (${list.timeZone})`),
        live,
        btn({ label: 'New schedule', icon: 'plus', onclick: () => open(NEW) })));

    const rows = filterRows(list.schedules, filter);
    const showPool = list.pool && filter === 'all';
    const empty = () => {
      const box = emptyState('An automation is a prompt that Autopilot runs by itself: at a time you choose, once, or when an event happens, as one headless Claude Code run in the repository folder.',
        null, 'No automations yet');
      put(box, btn({ label: 'New schedule', kind: 'primary', onclick: () => open(NEW) }));
      return h('section', { class: 'panel auto-empty' }, box, templateButtons());
    };
    const table = list.schedules.length === 0 && !list.pool
      ? empty()
      : h('section', { class: 'panel auto-table' },
        h('div', { class: 'auto-ph' }, h('h2', {}, 'All automations'), h('span', { class: 'hint' }, 'needing a look first, then by next run')),
        h('table', {},
          h('thead', {}, h('tr', {}, COLUMNS.map(c => h('th', { scope: 'col' }, c)))),
          h('tbody', {}, rows.map(row), showPool ? poolRow(list.pool) : null,
            rows.length === 0 && !showPool ? h('tr', { class: 'auto-none' }, h('td', { colspan: String(COLUMNS.length) }, h('span', { class: 'hint' }, 'No automation matches this filter.'))) : null)));

    const banner = list.importable > 0 && selected !== IMPORT
      ? h('div', { class: 'auto-banner', role: 'status' },
        h('span', {}, `${list.importable} Claude app ${list.importable === 1 ? 'task' : 'tasks'} can be copied here, once. They start off.`),
        btn({ label: 'Import', onclick: openImport }))
      : null;
    const side = selected === IMPORT ? importPanel() : selected ? panel() : null;
    // put, not append: a missing banner or panel must not print "null" (NoNullTextInPagesTests).
    put(clear(root), head, banner, h('div', { class: side ? 'auto-main with-panel' : 'auto-main' }, h('div', { class: 'auto-left' }, table, claudeAppSection(list.claudeApp)), side));
  }

  async function openImport() {
    try {
      importList = (await get(`${base}/import`)).tasks;
      ticks = new Set(importList.filter(t => t.ticked).map(t => t.taskId));
      selected = IMPORT; detail = null;
      draw();
    } catch (e) { toast(e.message, true); }
  }

  function importPanel() {
    const offered = importList.filter(t => !t.cannotImport && !t.imported);
    const refused = importList.filter(t => t.cannotImport);
    const go = btn({ label: 'Import ticked', kind: 'primary', onclick: async () => {
      try {
        const done = await post(`${base}/import`, { taskIds: [...ticks] });
        toast(done.created.length ? `Imported ${done.created.length}. Turn each off in the Claude app, then on here.` : 'Nothing new to import.');
        selected = null;
        await load();
      } catch (e) { toast(e.message, true); }
    } });
    return h('aside', { class: 'panel rp auto-panel', 'aria-label': 'Import from the Claude app' },
      panelHead('Import from the Claude app', null, () => { selected = null; draw(); }),
      h('div', { class: 'auto-body' },
        h('p', { class: 'hint' }, 'A one-time copy: the prompt is copied once and edited here afterwards. Imported schedules start off, so nothing runs twice.'),
        offered.length === 0 ? h('p', { class: 'hint' }, 'Nothing left to import.') : h('ul', { class: 'auto-import' }, offered.map(t => h('li', {},
          h('label', {},
            h('input', { type: 'checkbox', checked: ticks.has(t.taskId), onchange: ev => { if (ev.target.checked) ticks.add(t.taskId); else ticks.delete(t.taskId); } }),
            ' ', h('b', {}, t.name), ' ', h('span', { class: 'sub' }, `${t.taskId} · ${t.when}`),
            t.ticked ? null : h('span', { class: 'hint' }, ' (only fed the old site, not ticked)'),
            t.extraWriteFolders.length ? h('div', { class: 'sub' }, `may write to ${t.extraWriteFolders.join(', ')}`) : null)))),
        refused.length ? h('div', {}, refused.map(t => h('p', { class: 'hint' }, `cannot import: ${t.taskId}: ${t.cannotImport}`))) : null,
        h('div', { class: 'auto-actions' }, offered.length ? go : null)));
  }

  // The Claude app tasks that run in the Claude app: a read-only mirror of its export (no switch, no button; Import above copies one).
  function claudeAppSection(app) {
    if (!app || app.tasks.length === 0) return null;
    const note = mirrorNote(app);
    return h('section', { class: 'panel auto-table auto-app', 'aria-label': 'Claude app tasks' },
      h('div', { class: 'auto-ph' }, h('h2', {}, 'Claude app tasks'), h('span', { class: 'hint' }, 'run by the Claude app, shown here read only')),
      note ? h('p', { class: 'hint auto-app-note' + (app.stale ? ' stale' : ''), role: 'status' }, note) : null,
      h('ul', { class: 'auto-app-list' }, app.tasks.map(t => h('li', { class: t.enabled ? '' : 'off' },
        h('div', { class: 'name' }, t.name, ' ', h('span', { class: 'chip' }, t.enabled ? 'on' : 'off')),
        h('div', { class: 'sub' }, t.schedule || t.cron || 'schedule not in the export',
          t.enabled ? ` · next ${t.nextRunAt ? whenShort(t.nextRunAt) : 'not in the export'}` : ''),
        t.runs.length === 0
          ? h('div', { class: 'sub' }, 'no runs in the export')
          : h('div', {},
            h('span', { class: 'auto-runs', role: 'img', 'aria-label': `last runs: ${t.runs.map(r => r.status || 'unknown').join(', ')}` },
              [...t.runs].reverse().map(r => h('i', { class: mirrorBarClass(r), title: r.status || 'unknown' }))),
            ' ', h('span', { class: 'sub' }, `last run ${t.lastRunAt ? whenShort(t.lastRunAt) : 'not in the export'}${t.totalRuns === null ? '' : ` · ${t.totalRuns} runs in all`}`)),
        t.lastSummary ? h('div', { class: 'sub auto-summary' }, `Last summary: ${firstLine(t.lastSummary, 240)}`) : null))));
  }

  // The pool's own night schedule: read-only, no switch; its name links to the Pool page where it is changed.
  function poolRow(p) {
    return h('tr', { class: 'pool-row' },
      h('td', {}, h('div', { class: 'name' }, h('a', { href: p.href }, p.name)), h('div', { class: 'sub' }, 'pool schedule · changed on the Pool page')),
      h('td', {}, p.when),
      h('td', { class: 'mono' }, p.nextRun ? whenShort(p.nextRun) : '—'),
      h('td', {}, h('span', { class: 'sub' }, p.lastStartedAt ? `started ${whenShort(p.lastStartedAt)}` : 'not started yet')),
      // ADR 0225: a night job that could not open the workspace left a failure file newer than the last start; show it as failed with its reason.
      h('td', {}, (p.failures || []).map(f => h('div', { class: 'sub auto-summary pool-failed', role: 'status' },
        h('span', { class: 'chip bad' }, 'failed'), ` ${f.job} ${whenShort(f.at)} (Autopilot ${f.version}): ${firstLine(f.message, 240)}`))),
      h('td', {}, p.installedState === 'unknown'
        ? [h('span', { class: 'chip' }, 'unknown'), h('div', { class: 'sub' }, firstLine(p.installedError || '', 240))]
        : h('span', { class: 'chip' + (p.installed ? ' ok' : '') }, p.installed ? 'in the scheduler' : 'not installed')));
  }

  function row(s) {
    const text = lastRunText(s.lastRun);
    const once = triggerOf(s) === 'once';
    const ran = once && s.ranAt;
    const sw = h('button', {
      type: 'button', class: 'auto-switch' + (s.enabled ? ' on' : ''), role: 'switch', 'aria-checked': String(s.enabled), 'aria-label': `${s.name} on`,
      onclick: async ev => {
        ev.stopPropagation();
        if (!s.enabled && s.claudeAppWarning) {
          const yes = await ask({ title: `Turn on ${s.name}?`, body: s.claudeAppWarning, confirm: 'Turn on anyway' });
          if (!yes) return;
        }
        act(() => post(`${base}/${encodeURIComponent(s.id)}/${s.enabled ? 'off' : 'on'}`));
      },
    });
    const tr = h('tr', {
      class: (s.id === selected ? 'sel ' : '') + (s.enabled ? '' : 'off') + (ran ? ' ran' : ''), tabindex: '0', 'aria-selected': String(s.id === selected),
      onclick: () => open(s.id),
      onkeydown: ev => { if (ev.key === 'Enter') open(s.id); },
    },
    h('td', {}, h('div', { class: 'name' }, s.name),
      h('div', { class: 'sub' }, s.id, s.importedFrom ? ' · imported' : '', ran ? ' · ran, leaves the list in 14 days' : ''),
      once && s.why ? h('div', { class: 'sub auto-why' }, `Why: ${firstLine(s.why)}`) : null,
      once && s.nextStep ? h('div', { class: 'sub auto-next' }, `Next step: ${firstLine(s.nextStep)}`) : null),
    h('td', {}, s.when),
    h('td', { class: 'mono' }, s.enabled ? whenShort(s.nextRun) : '—'),
    h('td', {}, text.chip
      ? [h('span', { class: 'chip ' + chipKind(s.lastRun) }, h('span', { class: 'dot', 'aria-hidden': 'true' }), text.chip), ' ', h('span', { class: 'sub' }, text.small)]
      : h('span', { class: 'sub' }, s.importedFrom ? 'imported, not run here yet' : text.small)),
    h('td', {}, h('span', { class: 'auto-runs', role: 'img', 'aria-label': `last runs: ${s.last7.join(', ')}` },
      s.last7.map(state => h('i', { class: barClass(state), title: state })))),
    h('td', {}, sw));
    return tr;
  }

  function panel() {
    const isNew = selected === NEW;
    const base0 = { id: '', name: '', prompt: '', repeat: 'daily', at: '09:00', date: null, model: null, timeLimitMinutes: 45, mcpServers: [], extraWriteFolders: [], enabled: false, runs: [], why: null, nextStep: null, eventKind: null, eventLabel: null };
    const s = isNew ? { ...base0, ...(draft || {}) } : detail;
    if (!s) return h('aside', { class: 'panel auto-panel' }, 'Loading…');
    const trigger0 = triggerOf(s);
    // The repeat of an event automation is a stored word, not a day list: the form starts from "every day".
    const mode = s.everyMinutes && trigger0 === 'schedule' ? { mode: 'interval', days: [] } : repeatMode(trigger0 === 'schedule' ? s.repeat : 'daily');
    let days = [...mode.days];

    const id = h('input', { id: 'auto-id', value: s.id, readonly: !isNew, class: 'mono', 'aria-label': 'Id' });
    const name = h('input', { id: 'auto-name', value: s.name, oninput: () => { if (isNew && !id.dataset.touched) id.value = slug(name.value); } });
    id.addEventListener('input', () => { id.dataset.touched = '1'; });
    // Trigger: a schedule (time of day and repeat), once (one date), or on an event of the project.
    const trigger = h('select', { id: 'auto-trigger', onchange: () => sync() },
      TRIGGERS.map(([v, t]) => h('option', { value: v, selected: v === trigger0 }, t)));
    const repeat = h('select', { id: 'auto-repeat', onchange: () => sync() },
      [['daily', 'every day'], ['weekdays', 'weekdays'], ['days', 'days of the week'], ['interval', 'every N minutes']].map(([v, t]) => h('option', { value: v, selected: v === mode.mode }, t)));
    const at = h('input', { id: 'auto-at', class: 'mono', value: s.at, size: '5', placeholder: 'HH:mm' });
    const every = h('input', { id: 'auto-every', class: 'mono', type: 'number', min: '5', max: '1440', value: String(s.everyMinutes || 60), size: '4', 'aria-label': 'Minutes between runs' });
    const dateInput = h('input', { id: 'auto-date', type: 'date', value: s.date || '' });
    const eventKind = h('select', { id: 'auto-event', onchange: () => sync() },
      EVENT_KINDS.map(([v, t]) => h('option', { value: v, selected: v === s.eventKind }, t)));
    // A select reads its choice from the picked option; until the person changes one, the stored values stand.
    const triggerNow = () => trigger.value || trigger0;
    const repeatNow = () => repeat.value || mode.mode;
    const eventNow = () => eventKind.value || s.eventKind || EVENT_KINDS[0][0];
    const eventLabel = h('input', { id: 'auto-event-label', value: s.eventLabel || '', placeholder: 'the label, for example bug' });
    const why = h('textarea', { id: 'auto-why', rows: '2', placeholder: 'why this exists' }, s.why || '');
    const nextStep = h('textarea', { id: 'auto-next', rows: '2', placeholder: 'what the agent should do first' }, s.nextStep || '');
    const dayRow = h('span', { class: 'bt-seg days', role: 'group', 'aria-label': 'Days' }, DAYS.map(d => {
      const b = h('button', { type: 'button', class: 'bt-seg-item', 'aria-pressed': String(days.includes(d)), onclick: () => {
        days = days.includes(d) ? days.filter(x => x !== d) : [...days, d];
        b.setAttribute('aria-pressed', String(days.includes(d)));
      } }, DAY_LABELS[d]);
      return b;
    }));
    const prompt = h('textarea', { id: 'auto-prompt', class: 'mono', rows: '9', spellcheck: 'false' }, s.prompt);
    const model = h('input', { id: 'auto-model', value: s.model || '', placeholder: "project default" });
    const limit = h('input', { id: 'auto-limit', class: 'mono', type: 'number', min: '1', value: String(s.timeLimitMinutes), size: '3' });
    let mcp = [...s.mcpServers];
    const mcpNames = [...new Set([...(list.mcpServers || []), ...s.mcpServers])];
    const tags = h('span', { class: 'tags' }, mcpNames.length === 0 ? h('span', { class: 'hint' }, 'No MCP servers in the project\'s .mcp.json.') : mcpNames.map(n => {
      const t = btn({ label: n, pressed: mcp.includes(n), onclick: () => {
        mcp = mcp.includes(n) ? mcp.filter(x => x !== n) : [...mcp, n];
        t.setAttribute('aria-pressed', String(mcp.includes(n)));
      } });
      return t;
    }));
    const folders = h('textarea', { id: 'auto-folders', class: 'mono', rows: '2', spellcheck: 'false', placeholder: 'one absolute folder per line' }, s.extraWriteFolders.join('\n'));
    const commands = h('textarea', { id: 'auto-commands', class: 'mono', rows: '2', spellcheck: 'false', placeholder: 'one command prefix per line, for example mytool query' }, (s.allowedCommands || []).join('\n'));
    const passEnv = h('textarea', { id: 'auto-pass-env', class: 'mono', rows: '2', spellcheck: 'false', placeholder: 'one variable name per line, no values' }, (s.passEnvironment || []).join('\n'));

    // The fields of each trigger (D-090): a schedule has Repeats and At (Days for "days of the week"), once has Date, At, Why
    // and Next step, an event has the event and, for "a task gets a label", the label.
    const fields = {
      repeat: label('Repeats', repeat), every: label('Every (minutes, 5 to 1440)', every), at: label('At', at), date: label('Date', dateInput), days: label('Days', dayRow, null, false, 'div'),
      event: label('Event', eventKind), eventLabel: label('Label', eventLabel), why: label('Why', why), nextStep: label('Next step', nextStep),
    };
    function sync() {
      const t = triggerNow();
      const shown = {
        repeat: t === 'schedule', every: t === 'schedule' && repeatNow() === 'interval', at: t !== 'event', date: t === 'once', days: t === 'schedule' && repeatNow() === 'days',
        event: t === 'event', eventLabel: t === 'event' && eventNow() === 'task-labelled', why: t === 'once', nextStep: t === 'once',
      };
      for (const [k, el] of Object.entries(fields)) {
        if (shown[k]) el.removeAttribute('hidden'); else el.setAttribute('hidden', '');
      }
    }
    sync();

    // An empty event kind turns an event trigger off on the server; why and next step are kept only for once.
    const body = () => {
      const t = triggerNow();
      return {
        id: id.value.trim(), name: name.value.trim(), prompt: prompt.value,
        repeat: t === 'once' ? 'none' : repeatNow() === 'interval' ? 'daily' : repeatValue(repeatNow(), days),
        everyMinutes: t === 'schedule' && repeatNow() === 'interval' ? Number(every.value) || 60 : 0, at: t === 'event' ? '00:00' : at.value.trim(),
        date: t === 'once' ? dateInput.value || null : null,
        eventKind: t === 'event' ? eventNow() : '', eventLabel: t === 'event' && eventNow() === 'task-labelled' ? eventLabel.value.trim() : null,
        why: t === 'once' ? why.value : null, nextStep: t === 'once' ? nextStep.value : null,
        model: model.value.trim() || null, timeLimitMinutes: Number(limit.value) || 45, mcpServers: mcp, extraWriteFolders: folderList(folders.value), allowedCommands: folderList(commands.value),
        passEnvironment: folderList(passEnv.value),
      };
    };

    const save = btn({ label: isNew ? 'Create' : 'Save', kind: 'primary', onclick: async () => {
      try {
        const saved = isNew ? await post(base, body()) : await putApi(`${base}/${encodeURIComponent(s.id)}`, body());
        selected = saved.id;
        detail = saved;
        toast('Saved.');
        await load();
      } catch (e) { toast(e.message, true); }
    } });

    const actions = h('div', { class: 'auto-actions' }, save,
      isNew ? null : btn({ label: 'Run now', onclick: () => act(() => post(`${base}/${encodeURIComponent(s.id)}/run`), 'Started. The run shows up in a few seconds.') }),
      h('span', { class: 'spacer' }),
      isNew ? null : btn({ label: 'Delete', kind: 'danger', onclick: async () => {
        const yes = await ask({ title: `Delete ${s.name}?`, body: 'The schedule, its job in the scheduler and its runs are removed.', confirm: 'Delete', danger: true });
        if (!yes) return;
        await act(async () => { const r = await del(`${base}/${encodeURIComponent(s.id)}`); if (r && r.note) toast(r.note, true); return r; }, 'Deleted.');
        selected = null; detail = null; draw();
      } }));

    // A built-in automation runs Autopilot's own code: its settings live in Settings, so the panel only shows what it does and its runs.
    if (s.kind) {
      return h('aside', { class: 'panel rp auto-panel', 'aria-label': s.name, 'data-kind': s.kind },
        panelHead(s.name,
          s.running ? h('span', { class: 'chip run' }, h('span', { class: 'dot', 'aria-hidden': 'true' }), 'running') : null,
          () => { selected = null; detail = null; draw(); }),
        h('div', { class: 'auto-body' },
          h('p', { class: 'hint' }, 'Built-in. ' + s.prompt),
          h('p', {}, 'Runs ' + s.when + '. Switching it off also switches off intake.github.enabled in Settings.'),
          actions,
          runsList(s)));
    }

    return h('aside', { class: 'panel rp auto-panel', 'aria-label': isNew ? 'New schedule' : s.name },
      panelHead(isNew ? 'New schedule' : s.name,
        s.running ? h('span', { class: 'chip run' }, h('span', { class: 'dot', 'aria-hidden': 'true' }), 'running') : null,
        () => { selected = null; detail = null; draw(); }),
      h('div', { class: 'auto-body' },
        isNew ? label('Id', id, 'a slug, for example nightly-docs') : null,
        label('Name', name),
        label('Trigger', trigger),
        h('div', { class: 'row' }, fields.repeat, fields.event, fields.date, fields.at),
        fields.days, fields.eventLabel, fields.why, fields.nextStep,
        label('Prompt', prompt, 'what the agent is told, run unchanged'),
        h('div', { class: 'row' }, label('Model', model), label('Stop after (minutes)', limit)),
        label('MCP servers', tags, 'only these are given to the run', false, 'div'),
        label('Folders outside the repository it may write to', folders),
        label('Extra shell commands only this schedule may run', commands, 'a command prefix per line; no shell operators, no autopilot command'),
        label('Environment variables only this schedule\'s agent gets', passEnv,
          'names only, one per line, for example DBUS_SESSION_BUS_ADDRESS and XDG_RUNTIME_DIR. Warning: they can give this schedule\'s agent, everything it starts (dotnet build and dotnet test of repository code included, and the MCP servers of .mcp.json) and the repository code it builds or runs access to your login keyring and your user session bus, with all their secrets. Set them only for a prompt and a repository you trust. Not allowed with an event trigger. ANTHROPIC_* and AUTOPILOT_* are refused. A run started by cron gets a variable only when the crontab sets it. Other agents and the gate\'s build and test commands never get them.'),
        s.environmentHint ? h('p', { class: 'hint bad-text', role: 'note' }, s.environmentHint) : null,
        actions,
        isNew ? null : runsList(s)));
  }

  function runsList(s) {
    const runs = s.runs || [];
    return h('div', { class: 'auto-runs-list' },
      h('h4', { class: 'sec' }, 'Runs ', h('span', { class: 'c' }, 'last 20')),
      runs.length === 0 ? h('p', { class: 'hint' }, 'No runs yet.') : h('div', { class: 'hist' }, runs.map(r => runItem(s, r))));
  }

  function runItem(s, r) {
    const dotKind = r.state === 'running' ? 'run' : r.needsLook ? (r.state === 'failed' ? 'f' : 's') : '';
    const log = h('pre', { class: 'auto-log', hidden: true });
    const line = h('button', { type: 'button', class: 'auto-run', 'aria-expanded': 'false', onclick: async () => {
      if (!log.hidden) { log.hidden = true; line.setAttribute('aria-expanded', 'false'); return; }
      try { log.textContent = (await get(`${base}/${encodeURIComponent(s.id)}/runs/${r.id}/log`)).text || '(no log)'; } catch (e) { log.textContent = e.message; }
      log.hidden = false; line.setAttribute('aria-expanded', 'true');
    } },
    h('span', { class: 'd ' + dotKind, 'aria-hidden': 'true' }),
    h('span', { class: 'mono' }, whenShort(r.startedAt)),
    h('span', { class: r.needsLook ? 'bad-text' : '' }, r.state === 'running' ? `running · ${durationText(r)}` : firstLine(r.summary) || r.state),
    h('span', { class: 'mono' }, costText(r.costUsd)));
    return h('div', { class: 'auto-run-item' }, line, log);
  }

  await load();
  live.beat(true);
  return () => { stopped = true; live.stop(); };
}

/** The head of the side panel, as on the Pipeline's detail panel: the title, an optional chip and the close button. */
function panelHead(title, chip, onClose) {
  return h('div', { class: 'rp-head' }, h('span', { class: 'title' }, title),
    h('span', { class: 'acts' }, chip, h('button', { type: 'button', class: 'xbtn', 'aria-label': 'Close', onclick: onClose }, '×')));
}

// A field with its caption. A group of buttons gets a div, not a label: a click on a label's text would press its first button.
function label(text, input, hint, hidden = false, tag = 'label') {
  return h(tag, { class: 'f', hidden }, h('span', {}, text), hint ? h('span', { class: 'hint' }, hint) : null, input);
}

function slug(text) {
  return String(text).toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '').slice(0, 64);
}
