// The Ctrl+K command palette (task 675): one search field and one list in groups (Tasks, Actions, Pages, Projects).
// The rules (matching, ranking, groups, actions) are in commandpalettemodel.js; this file draws them in a native <dialog>.
import { h, clear, put, toast } from './dom.js';
import { buildPalette, isPaletteShortcut, emptyText, HINT } from './commandpalettemodel.js';
import { listKeyAction } from './projectswitchkeys.js';

const SEARCH_ICON = (() => {
  const ns = 'http://www.w3.org/2000/svg';
  if (typeof document.createElementNS !== 'function') return () => h('span', { 'aria-hidden': 'true' });
  return () => {
    const svg = document.createElementNS(ns, 'svg');
    for (const [k, v] of Object.entries({ width: '16', height: '16', viewBox: '0 0 16 16', 'aria-hidden': 'true' })) svg.setAttribute(k, v);
    const circle = document.createElementNS(ns, 'circle');
    for (const [k, v] of Object.entries({ cx: '7', cy: '7', r: '4.5', fill: 'none', stroke: 'currentColor', 'stroke-width': '1.6' })) circle.setAttribute(k, v);
    const path = document.createElementNS(ns, 'path');
    for (const [k, v] of Object.entries({ d: 'M10.5 10.5 14 14', stroke: 'currentColor', 'stroke-width': '1.6' })) path.setAttribute(k, v);
    svg.append(circle, path);
    return svg;
  };
})();

const ICONS = { 'new-task': '+', pause: '❙❙', resume: '▶', triage: '↻', page: '→' };
const base = (key) => `/projects/${encodeURIComponent(key)}`;

// Text with the matched parts marked (bold with a blue underline, never a colour fill).
const parts = (list) => (list ?? []).map((p) => (p.mark ? h('mark', {}, p.text) : p.text));

/**
 * api: { get, post }. context(): { key (null outside a project), projects }. readTasks(key) gives the list of the Tasks page,
 * readPool(key) gives 'running' | 'paused' | 'stopped' | null. navigate(hash) goes to an address, pickProject(key) switches
 * project and keeps the page, requestNewTask(key, title) asks the Tasks page for its New task form.
 * Returns { open, close, isOpen }.
 */
export function commandPalette({ api, context, readTasks, readPool, navigate, pickProject, requestNewTask }) {
  const listId = 'command-palette-list';
  let dialog = null;
  let input = null;
  let list = null;
  let notice = null;
  let closeButton = null;
  let before = null;
  let active = 0;
  let model = null;
  let generation = 0;
  let poolGeneration = 0;
  const state = { query: '', key: null, projects: [], tasks: { status: 'idle', data: null }, pool: null, local: true };

  const isOpen = () => !!dialog?.open;

  function build() {
    if (dialog) return;
    input = h('input', {
      type: 'text', class: 'cp-input', role: 'combobox', 'aria-expanded': 'true', 'aria-controls': listId, 'aria-autocomplete': 'list',
      'aria-label': 'Search tasks, pages and actions', autocomplete: 'off', spellcheck: 'false',
      oninput: () => { state.query = input.value; active = 0; draw(); },
      onkeydown: onInputKey,
    });
    closeButton = h('button', { type: 'button', class: 'bt i cp-close', 'aria-label': 'Close', title: 'Close', onclick: () => close() }, '✕');
    notice = h('div', { class: 'cp-msg', role: 'status', hidden: true });
    list = h('ul', { class: 'cp-list', id: listId, role: 'listbox', 'aria-label': 'Results' });
    const kbd = (t) => h('kbd', {}, t);
    dialog = h('dialog', { class: 'cp', 'aria-label': 'Command palette' },
      h('div', { class: 'cp-head' }, SEARCH_ICON(), input, h('span', { class: 'cp-kbd' }, 'Esc'), closeButton),
      notice, list,
      h('div', { class: 'cp-foot' },
        h('span', {}, kbd('↑'), kbd('↓'), ' move'), h('span', {}, kbd('Enter'), ' open'), h('span', {}, kbd('Esc'), ' close'),
        h('span', { class: 'cp-foot-end' }, 'Alt+P switches project only')));
    dialog.addEventListener('cancel', (e) => { e.preventDefault(); close(); });
    dialog.addEventListener('click', (e) => { if (e.target === dialog) close(); });
    dialog.addEventListener('keydown', trapTab);
    document.body.append(dialog);
  }

  function trapTab(e) {
    if (e.key !== 'Tab') return;
    const items = [input, closeButton, ...list.querySelectorAll('button')].filter((el) => el && !el.disabled && !el.hidden && el.offsetParent !== null);
    if (!items.length) { e.preventDefault(); input.focus(); return; }
    const first = items[0];
    const last = items[items.length - 1];
    if (e.shiftKey && (document.activeElement === first || !dialog.contains(document.activeElement))) { e.preventDefault(); last.focus(); }
    else if (!e.shiftKey && document.activeElement === last) { e.preventDefault(); first.focus(); }
  }

  function onInputKey(e) {
    if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); close(); return; }
    const rows = model?.rows ?? [];
    const act = listKeyAction(e.key, active, rows.length);
    if (!act) return;
    e.preventDefault();
    if (act.move !== undefined) { active = act.move; paintActive(); } else if (act.pick !== undefined) run(rows[act.pick]);
  }

  function paintActive() {
    const rows = model?.rows ?? [];
    let activeId = '';
    for (const el of list.querySelectorAll('[role="option"]')) {
      const on = el.dataset.rowId === rows[active]?.id;
      el.classList.toggle?.('on', on);
      el.setAttribute('aria-selected', String(on));
      if (on) { activeId = el.id; el.scrollIntoView?.({ block: 'nearest' }); }
    }
    if (activeId) input.setAttribute('aria-activedescendant', activeId); else input.removeAttribute('aria-activedescendant');
  }

  function rowEl(row) {
    const id = `cp-opt-${row.id}`;
    const attrs = { role: 'option', class: 'cp-row', id, 'data-row-id': row.id, 'aria-selected': 'false', onclick: () => run(row), onmousedown: (e) => e.preventDefault() };
    const enter = h('span', { class: 'cp-enter cp-kbd', 'aria-hidden': 'true' }, 'Enter');
    if (row.kind === 'task') {
      const meta = [h('span', { class: `badge${row.badge.kind ? ' ' + row.badge.kind : ''}` }, row.badge.text)];
      if (row.branch) meta.push(h('span', { class: 'mono branch' }, parts(row.branch)));
      if (row.pr) meta.push(h('span', {}, parts(row.pr)));
      if (row.labels.length) meta.push(h('span', { class: 'cp-labels' }, row.labels.map((l, i) => [i ? ', ' : null, ...parts(l)])));
      return h('li', attrs, h('span', { class: 'cp-id' }, parts(row.number)),
        h('span', { class: 'cp-main' }, h('span', { class: 'cp-title', title: row.title.map((p) => p.text).join('') }, parts(row.title)), h('span', { class: 'cp-meta' }, meta)), enter);
    }
    if (row.kind === 'project') {
      const mark = h('span', { class: 'ps-mark', 'aria-hidden': 'true' }, row.initial);
      mark.style.setProperty('--ps-hue', String(row.hue));
      return h('li', attrs, mark, h('span', { class: 'cp-main' }, h('span', { class: 'cp-title' }, parts(row.parts))),
        row.current ? h('span', { class: 'cp-hint cp-current', 'aria-label': 'Current project' }, '✓') : null, enter);
    }
    return h('li', attrs, h('span', { class: 'cp-ico', 'aria-hidden': 'true' }, ICONS[row.kind === 'page' ? 'page' : row.action] ?? '→'),
      h('span', { class: 'cp-main' }, h('span', { class: 'cp-title' }, parts(row.parts))),
      row.kind === 'action' && row.hint ? h('span', { class: 'cp-hint' }, row.hint) : null, enter);
  }

  function draw() {
    model = buildPalette({ ...state });
    if (active >= model.rows.length) active = Math.max(0, model.rows.length - 1);
    input.placeholder = model.placeholder;
    input.setAttribute('aria-label', state.key ? 'Search tasks, pages and actions' : 'Search projects');
    clear(list);
    list.setAttribute('aria-busy', String(model.groups.some((g) => g.loading)));
    for (const g of model.groups) {
      list.append(h('li', { class: 'cp-group', role: 'presentation' }, g.label));
      if (g.loading) list.append(h('li', { class: 'cp-loading', role: 'presentation' }, h('span', { class: 'cp-spin', 'aria-hidden': 'true' }), 'Loading tasks…'));
      else if (g.error) {
        list.append(h('li', { class: 'cp-error', role: 'alert' }, h('span', { class: 'cp-dot', 'aria-hidden': 'true' }),
          h('span', { class: 'cp-error-text' }, 'Tasks could not be loaded. Pages and actions still work.'),
          h('button', { type: 'button', class: 'bt g', onclick: () => loadTasks() }, 'Try again')));
      } else for (const row of g.rows) list.append(rowEl(row));
    }
    clear(notice);
    notice.hidden = !model.empty;
    if (model.empty) put(notice, h('strong', {}, emptyText(model.query)), state.key ? HINT : 'Search by a project name.');
    paintActive();
  }

  async function loadTasks() {
    if (!state.key) return;
    const mine = ++generation;
    const key = state.key;
    state.tasks = { status: 'loading', data: null };
    if (isOpen()) draw();
    try {
      const data = await readTasks(key);
      if (mine !== generation) return;
      state.tasks = { status: 'ready', data };
      state.local = data?.localTasks !== false;
    } catch {
      if (mine !== generation) return;
      state.tasks = { status: 'error', data: null };
    }
    if (isOpen()) draw();
  }

  async function loadPool() {
    const key = state.key;
    const mine = ++poolGeneration;
    let pool = null;
    try { pool = key ? await readPool(key) : null; } catch { pool = null; }
    if (mine !== poolGeneration) return;
    state.pool = pool;
    if (isOpen()) draw();
  }

  function open() {
    build();
    if (isOpen()) { input.focus(); return; }
    const ctx = context();
    before = document.activeElement ?? null;
    Object.assign(state, {
      query: '', key: ctx.key ?? null, projects: ctx.projects ?? [], pool: null, tasks: { status: 'idle', data: null },
      local: (ctx.projects ?? []).find((p) => p.key === ctx.key)?.taskSource !== 'azure-devops',
    });
    input.value = '';
    active = 0;
    dialog.showModal();
    draw();
    input.focus();
    // Pages, actions and projects work at once; the task list and the pool state arrive when they are read.
    loadTasks();
    loadPool();
  }

  function close(restore = true) {
    if (!isOpen()) return;
    generation++;
    poolGeneration++;
    dialog.close();
    const target = before;
    before = null;
    if (restore && target?.focus) target.focus();
  }

  async function run(row) {
    if (!row) return;
    const key = state.key;
    close(false);
    if (row.kind === 'task' || row.kind === 'page') { navigate(row.href); return; }
    if (row.kind === 'project') { pickProject(row.key); return; }
    try {
      if (row.action === 'new-task') requestNewTask(key, row.title ?? '');
      else if (row.action === 'pause') { await api.post(`${base(key)}/pool/pause`); toast('The pool is pausing. Running agents finish their task first.'); }
      else if (row.action === 'resume') { await api.post(`${base(key)}/pool/resume`); toast('Pause lifted. If no pool run is working, start it with Run pool.'); }
      else if (row.action === 'triage') { await api.post(`${base(key)}/tasks/${encodeURIComponent(row.taskId)}/triage`); toast('Triage is running. This takes a minute or two.'); }
    } catch (e) { toast(e.message, true); return; }
    if (row.action === 'new-task') navigate(`#/p/${encodeURIComponent(key)}/tasks`, true);
  }

  document.addEventListener('keydown', (e) => {
    if (!isPaletteShortcut(e)) return;
    e.preventDefault();
    if (isOpen()) close(); else open();
  });

  return { open, close, isOpen };
}
