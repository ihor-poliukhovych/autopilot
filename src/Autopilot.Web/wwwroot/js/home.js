import { get, post } from './api.js';
import { h, clear, toast, emptyState } from './dom.js';
import { waited } from './inbox.js';

// The Needs-you list of the workspace (#/needs): what waits for a person in every project, one action per item. It reads each project's
// own inbox (GET /projects/{key}/inbox), so it shows exactly what the Inbox tab shows. Master decisions answered
// today (inbox/answered) are a count with a link to that project's Inbox, so they can be reviewed.
// A row is one line: Task (#id and title, ellipsised), Project chip (only with several projects), Reason chip, Age, Actions.
// The long reason is collapsed behind a chevron: first a two-line summary, then the full text on demand.

const base = key => `/projects/${encodeURIComponent(key)}`;

/** The short chip of an item: the kind first, then a keyword of the free-text parkReason, else the fallback "Parked". */
export function reasonChip(item) {
  if (item.kind === 'paused') return { label: 'Paused', tone: 'warn' };
  if (item.kind === 'question') return { label: 'Needs an answer', tone: 'warn' };
  if (item.kind === 'report') return { label: 'Report ready', tone: 'ok' };
  const t = String(item.parkReason || '').toLowerCase();
  if (/undone|undid|rolled back|reverted|after (the )?merge|post-merge/.test(t)) return { label: 'Merge undone', tone: 'bad' };
  if (/stale|branch (has )?moved/.test(t)) return { label: 'Triage stale', tone: 'warn' };
  if (/\bslice/.test(t)) return { label: 'Slice failed', tone: 'bad' };
  if (/\bgate\b/.test(t)) return { label: 'Gate rejected', tone: 'bad' };
  if (/question|\banswer\b/.test(t)) return { label: 'Needs an answer', tone: 'warn' };
  if (/\bpaus/.test(t)) return { label: 'Paused', tone: 'warn' };
  return { label: 'Parked', tone: '' };
}

const reasonText = item => (item.kind === 'question' ? (item.question?.question || '').split(/\r?\n/).find(l => l.trim()) || item.parkReason : item.parkReason) || '';

const CODE = /`[^`]+`|[\w.-]+(?:[\\/][\w.-]+)+|\b[\w-]+\.(?:cs|csproj|slnx|js|mjs|json|md|css|html|ts|txt)\b/g;
/** Text as nodes, with code and file names in <code> (monospace). */
export function mono(text) {
  const out = [];
  let last = 0;
  for (const m of String(text).matchAll(CODE)) {
    if (m.index > last) out.push(text.slice(last, m.index));
    out.push(h('code', {}, m[0].replace(/^`|`$/g, '')));
    last = m.index + m[0].length;
  }
  if (last < text.length) out.push(text.slice(last));
  return out;
}

const GROUP_ORDER = ['Paused', 'Needs an answer', 'Done?', 'Gate rejected', 'Slice failed', 'Merge undone', 'Triage stale', 'Parked'];
const since = item => { const t = Date.parse(item.createdAt); return Number.isNaN(t) ? Infinity : t; };

/** Entries ({ project, item, chip }) grouped by reason label in a fixed order; oldest first inside a group. */
export function groupEntries(entries) {
  const map = new Map();
  for (const e of entries) { if (!map.has(e.chip.label)) map.set(e.chip.label, []); map.get(e.chip.label).push(e); }
  const rank = l => { const i = GROUP_ORDER.indexOf(l); return i < 0 ? GROUP_ORDER.length : i; };
  return [...map].sort((a, b) => rank(a[0]) - rank(b[0]))
    .map(([label, list]) => ({ label, entries: list.map((e, i) => ({ e, i })).sort((a, b) => since(a.e.item) - since(b.e.item) || a.i - b.i).map(x => x.e) }));
}

/** Reads every project's inbox; one failing project becomes an error entry and does not hide the others. */
export async function loadHome(projects) {
  return Promise.all(projects.map(async p => {
    const [inbox, answered] = await Promise.all([
      get(`${base(p.key)}/inbox`).then(items => ({ items: items || [] }), e => ({ error: e?.message || 'could not be read' })),
      get(`${base(p.key)}/inbox/answered`).then(a => a || [], () => []),
    ]);
    return { project: p, items: inbox.items || [], error: inbox.error || null, answered };
  }));
}

export async function render({ view, state }) {
  const projects = state?.projects || [];
  const list = h('div', { class: 'home-groups' });
  const body = h('div', { 'data-page': 'home' });
  view.append(h('h1', {}, 'Needs you'), body);
  let stopped = false;

  // The bar (summary, project filter, search) is built once and kept across reads, so typing in the search is never interrupted.
  let data = { entries: [], several: false, errors: [], decisions: [], checkedAt: null };
  const summaryLine = h('div', { class: 'home-summary', 'data-part': 'needs-summary', 'aria-live': 'polite' });
  const projectSelect = h('select', { class: 'home-project-filter', 'data-part': 'project-filter', 'aria-label': 'Filter by project', onchange: () => draw() });
  const search = h('input', { type: 'search', class: 'home-search', 'data-part': 'search', placeholder: 'Search tasks', 'aria-label': 'Search tasks', oninput: () => draw() });
  const filters = h('div', { class: 'home-filters' }, projectSelect, search);
  const bar = h('div', { class: 'home-bar' }, summaryLine, filters);
  const results = h('div', { 'data-part': 'results' });
  const tail = h('div', { 'data-part': 'tail' });
  const errorsBox = h('div', { 'data-part': 'errors' });
  body.append(errorsBox, bar, results, tail);

  const clock = d => d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' });
  const matches = (e, q, projectKey) => {
    if (projectKey && e.project.key !== projectKey) return false;
    if (!q) return true;
    const hay = [e.item.id, e.item.title, reasonText(e.item), e.chip.label, e.project.displayName, e.project.key].join(' ').toLowerCase();
    return q.split(/\s+/).every(w => hay.includes(w));
  };

  // Redraws the rows and the summary from the last read and the current filter and search; makes no request.
  function draw() {
    clear(results);
    clear(list);
    const { entries, several, checkedAt } = data;
    const projectKey = several ? projectSelect.value : '';
    const q = String(search.value || '').trim().toLowerCase();
    const shown = entries.filter(e => matches(e, q, projectKey));
    const groups = groupEntries(shown);
    bar.hidden = entries.length === 0;
    projectSelect.hidden = !several;
    const n = shown.length;
    const narrowed = shown.length !== entries.length;
    summaryLine.textContent = '';
    summaryLine.append(h('b', { 'data-part': 'summary-count' }, narrowed ? `${n} of ${entries.length} need you` : `${n} ${n === 1 ? 'needs' : 'need'} you`),
      ...groups.map(g => h('span', { class: 'home-count', 'data-part': 'summary-group' }, `${g.label} ${g.entries.length}`)));
    if (!entries.length) {
      if (!data.errors.length) {
        results.append(emptyState('Questions, parked tasks and pauses from every project show up here.', { href: '#/projects', label: 'Go to Projects' }, 'Nothing needs you'),
          h('p', { class: 'home-checked', 'data-part': 'last-check' }, `Last checked ${checkedAt ? clock(checkedAt) : 'just now'}`));
      }
      return;
    }
    if (!shown.length) { results.append(h('p', { class: 'home-nomatch', 'data-part': 'no-match' }, 'No tasks match the filter.')); return; }
    for (const g of groups) list.append(group(g, several));
    results.append(list);
  }

  async function load() {
    const read = await loadHome(projects);
    if (stopped) return;
    clear(errorsBox);
    clear(tail);
    const decisions = [];
    const errors = [];
    const entries = [];
    const several = read.filter(r => r.items.length).length > 1;
    for (const r of read) {
      const name = r.project.displayName || r.project.key;
      if (r.error) errors.push(h('div', { class: 'banner bad', 'data-part': 'home-error', 'data-project': r.project.key }, `${name}: the inbox could not be read (${r.error}).`));
      for (const item of r.items) entries.push({ project: r.project, item, chip: reasonChip(item) });
      if (r.answered.length) {
        decisions.push(h('li', { 'data-part': 'home-decisions', 'data-project': r.project.key },
          h('a', { href: `#/p/${encodeURIComponent(r.project.key)}/inbox` },
            `${name}: ${r.answered.length} master decision${r.answered.length === 1 ? '' : 's'} answered today, review in the Inbox`)));
      }
    }
    errorsBox.append(...errors);
    // The filter lists the projects that have items; a choice that no longer exists falls back to all.
    const keep = projectSelect.value;
    const withItems = read.filter(r => r.items.length).map(r => r.project);
    clear(projectSelect);
    projectSelect.append(h('option', { value: '' }, 'All projects'), ...withItems.map(p => h('option', { value: p.key }, p.displayName || p.key)));
    projectSelect.value = withItems.some(p => p.key === keep) ? keep : '';
    data = { entries, several, errors, decisions, checkedAt: new Date() };
    draw();
    if (decisions.length) tail.append(h('h2', {}, 'Decisions to review'), h('ul', { class: 'home-decisions' }, ...decisions));
  }

  // One section per reason chip: a header (collapse toggle, label, count, Retry all) and the rows, oldest first.
  const collapsed = new Set();
  function group(g, showProject) {
    const parked = g.entries.filter(e => e.item.kind === 'parked');
    const open = !collapsed.has(g.label);
    const rows = h('ul', { class: 'w-list home-list', 'data-part': 'group-rows' }, ...g.entries.map(e => row(e.project, e.item, showProject)));
    rows.hidden = !open;
    const caret = h('span', { class: 'w-group-caret', 'aria-hidden': 'true' }, open ? '▾' : '▸');
    const toggle = h('button', { type: 'button', class: 'w-group-toggle', 'data-part': 'group-toggle', 'aria-expanded': String(open) },
      caret,
      h('span', { class: 'w-group-label', 'data-part': 'group-label' }, `${g.label}, ${g.entries.length}`));
    toggle.addEventListener('click', () => {
      const nowOpen = rows.hidden;
      if (nowOpen) collapsed.delete(g.label); else collapsed.add(g.label);
      rows.hidden = !nowOpen;
      toggle.setAttribute('aria-expanded', String(nowOpen));
      caret.textContent = nowOpen ? '▾' : '▸';
    });
    const retryAll = parked.length ? h('button', { type: 'button', class: 'outline sm', 'data-part': 'retry-all', onclick: () => retryGroup(g.label, parked) }, 'Retry all') : null;
    return h('section', { class: 'w-group', 'data-group': g.label, 'data-count': String(g.entries.length) },
      h('div', { class: 'w-group-head' }, toggle, retryAll), rows);
  }

  // Asks first; a declined confirmation makes no call. Confirmed: the existing unpark endpoint, once per task.
  async function retryGroup(label, parked) {
    const n = parked.length;
    if (!confirm(`Retry all ${n} ${label.toLowerCase()} task${n === 1 ? '' : 's'}? Each goes back into the pool.`)) return;
    let failed = 0;
    for (const { project, item } of parked) {
      try { await post(`${base(project.key)}/pool/parked/${encodeURIComponent(item.id)}/unpark`); } catch (e) { failed++; toast(e.message, true); }
    }
    if (n - failed) toast(`${n - failed} task${n - failed === 1 ? '' : 's'} back in the pool.`);
    if (!stopped) await load();
  }

  function row(project, item, showProject) {
    const key = project.key;
    const name = project.displayName || key;
    // `done` is the toast, or a function of the server's answer that gives it.
    const act = async (path, done) => {
      try { const r = await post(`${base(key)}${path}`); toast(typeof done === 'function' ? done(r) : done); await load(); } catch (e) { toast(e.message, true); }
    };
    const actions = [];
    if (item.kind === 'paused') actions.push(h('button', { type: 'button', class: 'outline sm', 'data-action': 'resume', onclick: () => act('/pool/resume', r => r?.message || 'Pause lifted.') }, 'Resume'));
    else if (item.kind === 'parked') {
      actions.push(h('button', { type: 'button', class: 'outline sm', 'data-action': 'retry', title: 'Back to the pool: put the task back in the pool', onclick: () => act(`/pool/parked/${encodeURIComponent(item.id)}/unpark`, `#${item.id} is back in the pool.`) }, 'Retry'));
      actions.push(h('a', { class: 'btn sm', 'data-action': 'open', href: `#/p/${encodeURIComponent(key)}/tasks/${encodeURIComponent(item.id)}` }, 'Open'));
    } else actions.push(h('a', { class: 'btn outline sm', 'data-action': 'answer', href: `#/p/${encodeURIComponent(key)}/inbox` }, item.kind === 'done' ? 'Review' : 'Answer'));

    const why = reasonText(item);
    const chip = reasonChip(item);
    let detail = null;
    let chevron = null;
    if (why) {
      const summary = h('div', { class: 'w-summary', 'data-part': 'summary' }, ...mono(why));
      const full = h('div', { class: 'w-full', 'data-part': 'full' }, ...mono(why));
      const more = h('button', { type: 'button', class: 'link sm', 'data-part': 'more' }, 'Show full text');
      full.hidden = true;
      more.addEventListener('click', () => {
        full.hidden = !full.hidden;
        summary.hidden = !full.hidden;
        more.textContent = full.hidden ? 'Show full text' : 'Show less';
      });
      detail = h('div', { class: 'w-detail', 'data-part': 'detail' }, summary, full, more);
      detail.hidden = true;
      chevron = h('button', { type: 'button', class: 'w-chevron', 'data-part': 'chevron', 'aria-expanded': 'false', 'aria-label': 'Show the reason' }, '▸');
      chevron.addEventListener('click', () => {
        const open = detail.hidden;
        detail.hidden = !open;
        chevron.setAttribute('aria-expanded', String(open));
        chevron.textContent = open ? '▾' : '▸';
      });
    }
    const title = (item.kind === 'paused' ? '' : `#${item.id} `) + (item.title || '');
    return h('li', { class: 'w-row', 'data-kind': item.kind, 'data-project': key, 'data-id': item.id ?? '' },
      h('div', { class: 'w-line' },
        h('span', { class: 'w-toggle' }, chevron),
        h('span', { class: 'w-task', 'data-part': 'task', title },
          item.kind === 'paused' ? null : h('span', { class: 'w-id' }, `#${item.id}`),
          item.kind === 'paused' ? null : ' ',
          h('span', { class: 'w-title', 'data-part': 'title' }, item.title || '')),
        showProject ? h('span', { class: 'chip w-project', 'data-part': 'project' }, name) : null,
        h('span', { class: `chip w-reason ${chip.tone}`, 'data-part': 'reason' }, chip.label),
        h('span', { class: 'age', 'data-part': 'age' }, waited(item.createdAt)),
        h('span', { class: 'w-actions', 'data-part': 'actions' }, ...actions)),
      detail);
  }

  await load();
  return () => { stopped = true; };
}
