// The Ctrl+K command palette's rules (task 675), pure so Node can test them: the shortcut, matching and ranking of
// tasks, the actions for a state, and the groups in their fixed order. The drawing is in commandpalette.js.
import { projectName, initial, hue } from './projectswitchmodel.js';

/** The pages of a project, in tab order (the TABS list of app.js). */
export const PAGES = [
  ['inbox', 'Inbox'], ['tasks', 'Tasks'], ['pipeline', 'Pipeline'], ['pool', 'Pool'],
  ['automations', 'Automations'], ['knowledge', 'Knowledge'], ['decisions', 'Decisions'], ['settings', 'Settings'],
];

export const MAX_TASK_ROWS = 8;
export const PLACEHOLDER = 'Search tasks by #number, title, branch, PR or label';
export const PLACEHOLDER_OUTSIDE = 'Search projects';
export const HINT = 'Search by a task number like #42, a word of the title, a branch, a PR number or a label.';

/** Ctrl+K or Cmd+K, with no other modifier (Alt+P is the project switcher, Ctrl+Shift+K is the browser's). */
export function isPaletteShortcut(e) {
  const k = String(e?.key ?? '').toLowerCase();
  if (k !== 'k' || e.altKey || e.shiftKey) return false;
  return !!e.ctrlKey !== !!e.metaKey;
}

const norm = (s) => String(s ?? '').trim().toLowerCase();
const words = (s) => norm(s).split(/\s+/).filter(Boolean);
const NUMBER = /^#?(\d+)$/;
const PR_QUERY = /^pr\s*[#!]?\s*(\d+)$/i;

/** The number a query names ("#675", "675", "#67"), or null. */
export function numberQuery(query) {
  const m = NUMBER.exec(norm(query));
  return m ? m[1] : null;
}

/** The pull request number a task shows: "PR #n" in its status, its result or its last run's message, or a pull request link. */
export function prOf(item, card) {
  const texts = [card?.status?.text, card?.detail?.result, item?.lastRun?.message];
  for (const t of texts) {
    if (!t) continue;
    const m = /\bPR\s*[#!]?(\d+)/i.exec(String(t)) ?? /\/pull(?:request)?s?\/(\d+)/i.exec(String(t));
    if (m) return m[1];
  }
  return null;
}

/** The state badge of a task row: { text, kind } with kind '', 'ok', 'warn' or 'run'. */
export function stateBadge(item, card, running) {
  if (running) return { text: 'Running', kind: 'run' };
  const s = card?.status;
  if (s && (s.pill || s.text)) {
    const text = String(s.pill || s.text);
    return { text: text.length > 28 ? `${text.slice(0, 27)}…` : text, kind: s.tone === 'ok' ? 'ok' : (s.tone === 'wait' || s.tone === 'bad') ? 'warn' : '' };
  }
  const label = item?.triage?.label;
  if (label === 'agent-ready') return { text: 'Ready', kind: 'ok' };
  if (label === 'needs-human') return { text: 'Waits on you', kind: 'warn' };
  return { text: 'Not triaged', kind: '' };
}

/** Plain labels of a task (the depends-on:N machine labels stay out of the row). */
function labelsOf(item, card) {
  return (item?.labels ?? card?.labels ?? []).map(String).filter((l) => !/^depends-on:/i.test(l));
}

const titleHits = (title, q) => words(q).every((w) => title.toLowerCase().includes(w));

/** How well a task matches: 0 exact number, 1 number prefix, 2 title, 3 branch, 4 PR, 5 label; null for no match. */
export function rankOf(task, query) {
  const q = norm(query);
  if (!q) return null;
  const n = numberQuery(q);
  if (n !== null) {
    if (String(task.id) === n) return 0;
    if (String(task.id).startsWith(n)) return 1;
  }
  if (titleHits(task.title, q)) return 2;
  if (task.branch && task.branch.toLowerCase().includes(q)) return 3;
  const pr = PR_QUERY.exec(q)?.[1] ?? n;
  if (task.pr && pr !== null && task.pr === pr) return 4;
  if (task.labels.some((l) => l.toLowerCase().includes(q))) return 5;
  return null;
}

/** Splits text into [{ text, mark }] parts, marking every occurrence of the needles (case-insensitive). */
export function highlight(text, needles) {
  const t = String(text ?? '');
  const lower = t.toLowerCase();
  const spans = [];
  for (const needle of (needles ?? []).map(norm).filter(Boolean)) {
    let at = lower.indexOf(needle);
    while (at >= 0) { spans.push([at, at + needle.length]); at = lower.indexOf(needle, at + needle.length); }
  }
  spans.sort((a, b) => a[0] - b[0]);
  const merged = [];
  for (const s of spans) {
    const last = merged[merged.length - 1];
    if (last && s[0] <= last[1]) last[1] = Math.max(last[1], s[1]); else merged.push([...s]);
  }
  const out = [];
  let pos = 0;
  for (const [a, b] of merged) {
    if (a > pos) out.push({ text: t.slice(pos, a), mark: false });
    out.push({ text: t.slice(a, b), mark: true });
    pos = b;
  }
  if (pos < t.length || !out.length) out.push({ text: t.slice(pos), mark: false });
  return out;
}

/**
 * The task rows for a query from the list of the Tasks page: best match first, at most eight.
 * data: { items, cards, poolRunning, activeJobs }, as GET /projects/{key}/tasks answers.
 */
export function taskRows(data, query, key) {
  const q = norm(query);
  if (!q) return [];
  const n = numberQuery(q);
  const prQ = PR_QUERY.exec(q)?.[1] ?? n;
  const running = new Set([...Object.keys(data?.poolRunning ?? {}), ...Object.keys(data?.activeJobs ?? {})].map(String));
  const rows = [];
  for (const item of data?.items ?? []) {
    const id = String(item.id);
    const card = data.cards?.[id] ?? null;
    const task = { id, title: String(item.title ?? ''), branch: item.lastRun?.branch ?? null, pr: prOf(item, card), labels: labelsOf(item, card) };
    const rank = rankOf(task, q);
    if (rank === null) continue;
    rows.push({
      kind: 'task', id: `task-${id}`, taskId: id, rank,
      href: `#/p/${encodeURIComponent(key)}/tasks/${encodeURIComponent(id)}`,
      number: highlight(`#${id}`, rank <= 1 ? [`#${n}`] : []),
      title: highlight(task.title, titleHits(task.title, q) ? words(q) : []),
      badge: stateBadge(item, card, running.has(id)),
      branch: task.branch ? highlight(task.branch, rank === 3 ? [q] : []) : null,
      pr: task.pr ? highlight(`PR #${task.pr}`, rank === 4 ? [prQ] : []) : null,
      labels: task.labels.map((l) => highlight(l, rank === 5 ? [q] : [])),
    });
  }
  rows.sort((a, b) => a.rank - b.rank || Number(a.taskId) - Number(b.taskId) || a.taskId.localeCompare(b.taskId));
  return rows.slice(0, MAX_TASK_ROWS);
}

const matches = (label, query) => {
  const l = label.toLowerCase();
  return words(query).every((w) => l.includes(w));
};

/**
 * The actions for a state. pool: 'running' | 'paused' | other. local: the project has local tasks. data: the task list
 * (the triage action needs a task that exists). Each row: { kind: 'action', action, label, hint, parts }.
 */
export function actionRows({ query, pool, local, data }) {
  const q = norm(query);
  const out = [];
  if (local) {
    const isPage = PAGES.some(([, label]) => label.toLowerCase() === q);
    const row = (label, title) => ({ kind: 'action', id: 'action-new-task', action: 'new-task', label, title, hint: 'Opens the form on Tasks' });
    if (!q || matches('New task', q)) out.push(row('New task', ''));
    else if (!isPage) out.push(row(`New task "${String(query).trim()}"`, String(query).trim()));
  }
  if (pool === 'running' && matches('Pause the pool', q)) out.push({ kind: 'action', id: 'action-pause', action: 'pause', label: 'Pause the pool', hint: 'Running agents finish first' });
  if (pool === 'paused' && matches('Resume the pool', q)) out.push({ kind: 'action', id: 'action-resume', action: 'resume', label: 'Resume the pool', hint: 'Paused' });
  const n = numberQuery(q);
  if (n !== null) {
    const item = (data?.items ?? []).find((i) => String(i.id) === n);
    if (item) out.push({ kind: 'action', id: 'action-triage', action: 'triage', taskId: n, label: `${item.triage ? 'Re-triage' : 'Triage'} #${n}`, hint: String(item.title ?? '') });
  }
  return out.map((r) => ({ ...r, parts: highlight(r.label, r.title ? [] : words(q)) }));
}

export function pageRows(query, key) {
  return PAGES.filter(([, label]) => matches(label, query))
    .map(([id, label]) => ({ kind: 'page', id: `page-${id}`, page: id, label, href: `#/p/${encodeURIComponent(key)}/${id}`, parts: highlight(label, words(query)) }));
}

export function projectRows(projects, currentKey, query) {
  return (projects ?? []).filter((p) => matches(projectName(p), query))
    .map((p) => ({ kind: 'project', id: `project-${p.key}`, key: p.key, label: projectName(p), initial: initial(p), hue: hue(p.key), current: p.key === currentKey, parts: highlight(projectName(p), words(query)) }));
}

/**
 * Everything the palette shows for one state.
 * s: { query, key (null outside a project), projects, local, pool, tasks: { status: 'idle'|'loading'|'error'|'ready', data } }
 * Returns { placeholder, groups: [{ id, label, rows, loading?, error? }], rows (all, in order), empty, query }.
 */
export function buildPalette(s) {
  const query = String(s.query ?? '');
  const inProject = !!s.key;
  const groups = [];
  if (inProject) {
    const status = s.tasks?.status ?? 'idle';
    if (norm(query)) {
      if (status === 'loading' || status === 'idle') groups.push({ id: 'tasks', label: 'Tasks', rows: [], loading: true });
      else if (status === 'error') groups.push({ id: 'tasks', label: 'Tasks', rows: [], error: true });
      else {
        const rows = taskRows(s.tasks.data, query, s.key);
        if (rows.length) groups.push({ id: 'tasks', label: 'Tasks', rows });
      }
    }
    const actions = actionRows({ query, pool: s.pool, local: s.local, data: status === 'ready' ? s.tasks.data : null });
    if (actions.length) groups.push({ id: 'actions', label: 'Actions', rows: actions });
    const pages = pageRows(query, s.key);
    if (pages.length) groups.push({ id: 'pages', label: 'Pages', rows: pages });
  }
  const projects = projectRows(s.projects, s.key, query);
  if (projects.length) groups.push({ id: 'projects', label: 'Projects', rows: projects });
  const rows = groups.flatMap((g) => g.rows);
  const busy = groups.some((g) => g.loading || g.error);
  // Nothing matches: no row but the New task offer (which fits any text), and nothing still loading or failed.
  const empty = !!norm(query) && !busy && rows.every((r) => r.action === 'new-task');
  return { placeholder: inProject ? PLACEHOLDER : PLACEHOLDER_OUTSIDE, groups, rows, empty, query: query.trim() };
}

export function emptyText(query) {
  return `Nothing matches "${String(query).trim()}".`;
}
