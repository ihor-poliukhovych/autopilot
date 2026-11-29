import { get, post, put } from './api.js';
import { h, clear, toast, badge, ago, field, emptyState, busy, ask } from './dom.js';
import { pipelineHref } from './pipelinelink.js';
import { renderTree, expandedStore, findNode } from './tree.js';
import { parseEditRoute, renderShell } from './taskedit.js';
import { detailPanel, needsAnswer, questionBlock, placePanel } from './pipeline.js';

const TRACKER_NOTE = /live in its tracker/i;
const base = key => `/projects/${encodeURIComponent(key)}`;

/**
 * Master-detail: the task list is always in the left column, the selected task is on the right.
 * #/p/key/tasks/ID selects that task; otherwise the first task of the list is shown.
 */
export async function render(ctx) {
  const right = h('div', { class: 'app-right open', 'data-part': 'task-detail' });
  const left = h('div', { class: 'app-left stack', 'data-part': 'task-list' });
  const sel = { id: ctx.rest[0] ? String(ctx.rest[0]) : null, auto: !ctx.rest[0], paintList: () => {}, loadDetail: async () => {} };
  const editing = parseEditRoute(ctx.rest).edit;
  const layout = h('div', { class: 'app-layout tasks-layout', 'data-page': 'tasks' }, left, right);
  if (editing) layout.className += ' split';
  ctx.view.append(layout);

  const select = async id => {
    sel.id = String(id);
    sel.auto = false;
    sel.paintList();
    await sel.loadDetail();
    // The task opens level with the view; the list is not moved (D-044, panelOffset( in pipeline.js).
    placePanel(right);
  };
  sel.loadDetail = async () => {
    clear(right);
    if (!sel.id) { right.append(h('div', { class: 'card' }, emptyState('Pick a task in the list to see its text, triage and comments here.', null, 'Select a task'))); return; }
    if (editing && String(sel.id) === String(parseEditRoute(ctx.rest).id)) { right.append(renderShell(sel.id)); return; }
    const group = findNode(sel.tree || [], sel.id);
    if (group && group.counts) { await renderGroupPanel({ ...ctx, view: right }, group, sel.tree, select, async () => { await sel.reloadList?.(); await sel.loadDetail(); }); return; }
    await renderTaskPanel({ ...ctx, view: right }, sel, () => sel.reloadList?.());
  };
  const stop = await renderList({ ...ctx, view: left }, sel, select);
  await sel.loadDetail();
  return stop;
}

function descendantIds(node, out = new Set()) {
  for (const c of node.children || []) { out.add(c.id); descendantIds(c, out); }
  return out;
}

function allGroups(nodes, out = []) {
  for (const n of nodes) if (n.counts) { out.push(n); allGroups(n.children, out); }
  return out;
}

/** Right pane for a group row: kind, title, description, progress, direct children and the three group buttons. */
async function renderGroupPanel(ctx, group, tree, select, changed) {
  const { view, key } = ctx;
  const holder = h('div', { class: 'stack group-panel', 'data-part': 'group-detail' });
  view.append(holder);
  const c = group.counts;
  const total = c.done + c.inProgress + c.needsYou + c.notStarted;
  let description = '';
  try { description = (await get(`${base(key)}/tasks/${group.id}`)).task.body || ''; }
  catch (e) { toast(e.message, true); }

  const reload = async () => { if (changed) await changed(); };
  const attach = async number => {
    try { await post(`${base(key)}/tasks/${encodeURIComponent(number)}/parent`, { parentId: group.id }); }
    catch (e) { toast(`The task was created but not put in the group: ${e.message}`, true); }
  };
  const createIn = async (title, body) => {
    const created = await post(`${base(key)}/tasks`, { title, body, labels: [] });
    await attach(created.number ?? created.id);
    await reload();
  };

  const form = h('div', { class: 'stack', 'data-part': 'group-form' });
  const openForm = (heading, withBody, done) => {
    clear(form);
    const title = h('input', { type: 'text', maxlength: 300, required: true });
    const body = withBody ? h('textarea', { rows: 4, placeholder: 'What should change, and how will you know it works?' }) : null;
    const f = h('form', { class: 'card stack' },
      h('h3', {}, heading), field('Title', title), body ? field('Description', body) : null,
      h('div', { class: 'row' }, h('button', { class: 'primary', type: 'submit' }, 'Add'), h('button', { type: 'button', onclick: () => clear(form) }, 'Cancel')));
    f.addEventListener('submit', async ev => {
      ev.preventDefault();
      try { await done(title.value, body ? body.value : ''); toast('Added.'); } catch (e) { toast(e.message, true); }
    });
    form.append(f);
    title.focus();
  };

  const excluded = descendantIds(group);
  const targets = allGroups(tree).filter(g => g.id !== group.id && !excluded.has(g.id));
  const openMove = () => {
    clear(form);
    const picker = h('select', { 'aria-label': 'Move group to' },
      h('option', { value: '' }, 'Pick a group'),
      targets.map(g => h('option', { value: String(g.id) }, `#${g.id} ${g.title}`)));
    picker.addEventListener('change', async () => {
      if (!picker.value) return;
      try {
        await post(`${base(key)}/tasks/${encodeURIComponent(group.id)}/parent`, { parentId: Number(picker.value) });
        toast('Group moved.');
        await reload();
      } catch (e) { toast(e.message, true); }
    });
    form.append(h('div', { class: 'card row' }, picker, h('button', { type: 'button', onclick: () => clear(form) }, 'Cancel')));
  };

  holder.append(
    h('div', { class: 'page-head' }, h('div', {},
      h('div', { class: 'row' }, h('span', { class: 'chip tree-kind' }, group.kind || 'group'), h('span', { class: 'inbox-id' }, `#${group.id}`)),
      h('h1', {}, group.title))),
    h('div', { class: 'card stack' },
      h('p', { class: 'prewrap group-description' }, description || 'No description.'),
      h('div', { class: 'row' },
        h('span', { class: 'tree-progress group-progress', role: 'progressbar', 'aria-valuemin': '0', 'aria-valuemax': String(total), 'aria-valuenow': String(c.done) },
          h('span', { class: 'tree-progress-fill', style: `width:${total ? Math.round(100 * c.done / total) : 0}%` })),
        h('span', { class: 'muted small' }, `${c.done} of ${total}`))),
    h('div', { class: 'row group-actions' },
      h('button', { type: 'button', class: 'primary', onclick: () => openForm('New task in this group', true, createIn) }, '+ New task in this group'),
      h('button', { type: 'button', onclick: () => openForm('New sub-group', false, (t) => createIn(t, '')) }, '+ New sub-group'),
      h('button', { type: 'button', onclick: openMove }, 'Move group...')),
    form,
    h('section', { class: 'card stack', 'data-part': 'group-children' },
      h('h2', {}, 'Inside this group'),
      group.children.length
        ? group.children.map(ch => h('button', { type: 'button', class: 'group-child', 'data-id': String(ch.id), onclick: () => select(ch.id) },
          h('span', { class: 'inbox-id' }, `#${ch.id}`),
          h('span', { class: 'tree-title' }, ch.title),
          h('span', { class: `tree-status status-${ch.status.replace(/ /g, '-')}` }, ch.status)))
        : h('p', { class: 'muted' }, 'Nothing in this group yet.')));
}

function triageBadges(item) {
  if (!item.triage) return [badge('not triaged')];
  const t = item.triage;
  return [
    badge(t.label, t.label === 'agent-ready' ? 'ok' : 'warn'),
    badge(`${t.risk} risk`, t.risk === 'high' ? 'bad' : ''),
    t.stale ? badge('stale: text changed since triage', 'warn') : null,
  ];
}

function lastRun(item) {
  const r = item.lastRun;
  if (!r) return h('span', { class: 'muted' }, 'never');
  return h('a', { href: `#/p/${encodeURIComponent(r.projectKey)}/runs/${encodeURIComponent(r.id)}` }, `${r.outcome}${r.gateVerdict ? ', gate ' + r.gateVerdict : ''}`);
}

const STATES = [['', 'All', 'all'], ['needs-human', 'Needs a person', 'needsHuman'], ['agent-ready', 'Agent-ready', 'agentReady'], ['not-triaged', 'Not triaged', 'notTriaged'], ['stale', 'Stale triage', 'stale']];
const PAGE_SIZE = 25;
const TREE_PAGE_SIZE = 200;

async function renderList(ctx, sel, select) {
  const { view, key } = ctx;
  const holder = h('div', { class: 'stack' });
  view.append(holder);
  let timer = null;
  const query = { state: '', q: '', page: 1 };
  const selected = new Set(); // ids of the checked task rows; survives a list reload
  const expanded = expandedStore(`autopilot.tasks.tree.${key}`); // collapsed groups, remembered in localStorage

  // One search input for the life of the list, so typing keeps its focus while the list reloads under it.
  const search = h('input', { type: 'search', class: 'tb-search', placeholder: 'Search by title or number', 'aria-label': 'Search tasks', maxlength: 100 });
  let debounce = null;
  const runSearch = () => { query.q = search.value.trim(); query.page = 1; load().catch(e => toast(e.message, true)); };
  search.addEventListener('input', () => { clearTimeout(debounce); debounce = setTimeout(runSearch, 300); });
  search.addEventListener('keydown', ev => { if (ev.key === 'Enter') { clearTimeout(debounce); runSearch(); } });

  async function load() {
    const filtered = !!(query.state || query.q);
    const params = new URLSearchParams({ pageSize: String(filtered ? PAGE_SIZE : TREE_PAGE_SIZE), page: String(filtered ? query.page : 1) });
    if (query.state) params.set('state', query.state);
    if (query.q) params.set('q', query.q);
    const [data, tree] = await Promise.all([get(`${base(key)}/tasks?${params}`), filtered ? null : get(`${base(key)}/tasks/tree`)]);
    sel.data = data; // the detail panel takes the task's card from here, so selecting a task loads no list
    query.page = data.page;
    const keepFocus = document.activeElement === search;
    clear(holder);
    holder.append(toolbar(ctx, data, query, load, search, () => showAddForm(ctx, holder, load)));
    if (keepFocus) search.focus();
    if (data.legacyTaskFiles) {
      holder.append(h('div', { class: 'banner' }, 'This project still has task files in its folder. Run ', h('code', {}, 'autopilot task import-files'), ' to move them into the workspace so you can edit them here.'));
    }
    if (data.counts.all > 0 && !data.items.length) {
      holder.append(h('div', { class: 'card' }, emptyState('No task matches this filter.', { label: 'Clear the filter', onclick: () => { query.state = ''; query.q = ''; search.value = ''; query.page = 1; load().catch(e => toast(e.message, true)); } }, 'Nothing to show')));
      return data;
    }
    if (!data.items.length) {
      holder.append(h('div', { class: 'card' }, emptyState(data.localTasks ? 'Write down one thing you want done. It does not need to be perfect: triage tells you what is missing.' : 'No open work items were found in the tracker.', data.localTasks ? { label: 'Add a task', onclick: () => showAddForm(ctx, holder, load) } : { label: 'Check the task source', href: `#/p/${encodeURIComponent(key)}/settings` }, data.localTasks ? 'No tasks yet' : 'Nothing to show')));
      return data;
    }
    if (tree && tree.length) {
      sel.tree = tree;
      if (sel.auto || !sel.id) { sel.id = String(tree[0].id); sel.auto = false; }
      const box = h('div', { class: 'task-tree card', 'data-part': 'task-tree' });
      const byId = Object.fromEntries(data.items.map(i => [String(i.id), i]));
      const groups = [];
      const collect = ns => { for (const n of ns) if (n.counts) { groups.push(n); collect(n.children); } };
      collect(tree);
      const bar = h('div', { class: 'card row between bulk-bar', 'data-part': 'selection-bar', hidden: true });
      const moveTo = async (ids, parentId) => {
        try {
          for (const id of ids) await post(`${base(key)}/tasks/${encodeURIComponent(id)}/parent`, { parentId });
          selected.clear();
          toast(ids.length === 1 ? 'Task moved.' : `${ids.length} tasks moved.`);
          await load();
        } catch (e) { toast(e.message, true); await load().catch(() => {}); }
      };
      const bulk = {
        selected,
        toggle: (id, on) => { if (on) selected.add(String(id)); else selected.delete(String(id)); paintBar(); },
        check: node => {
          const check = h('input', {
            type: 'checkbox', class: 'tree-check', 'aria-label': `Select #${node.id}`,
            onclick: ev => { ev.stopPropagation(); bulk.toggle(node.id, ev.currentTarget.checked); },
          });
          check.checked = selected.has(String(node.id));
          return check;
        },
      };
      function paintBar() {
        clear(bar);
        bar.hidden = selected.size === 0;
        if (!selected.size) return;
        const picker = h('select', { 'aria-label': 'Move to group', hidden: true },
          h('option', { value: '' }, 'Pick a group'),
          groups.map(g => h('option', { value: String(g.id) }, `#${g.id} ${g.title}`)));
        picker.addEventListener('change', () => { if (picker.value) moveTo([...selected], Number(picker.value)); });
        bar.append(
          h('span', {}, `${selected.size} selected`),
          h('div', { class: 'row' },
            h('button', { type: 'button', onclick: () => { picker.hidden = !picker.hidden; } }, 'Move to group...'),
            picker,
            h('button', { type: 'button', onclick: async () => {
              const ids = [...selected];
              try {
                for (const id of ids) await post(`${base(key)}/pool`, { id: String(id) });
                toast(ids.length === 1 ? 'Added to the pool.' : `${ids.length} tasks added to the pool.`);
              } catch (e) { toast(e.message, true); }
            } }, 'Add to the pool'),
            h('button', { type: 'button', class: 'ghost', onclick: () => { selected.clear(); paint(); } }, 'Close')));
      }
      const paint = () => {
        renderTree(box, {
          nodes: tree, expanded, onSelect: select, onMove: (id, parentId) => moveTo([id], parentId),
          onRepaint: () => { paintBar(); sel.paintList(); },
          extra: node => bulk.check(node), rowId: node => `#${node.id} `,
          badges: node => { const item = byId[String(node.id)]; return item ? triageBadges(item) : null; },
        });
        paintBar(); sel.paintList();
      };
      sel.paintList = () => {
        for (const r of box.querySelectorAll('.tree-row')) {
          const on = r.dataset.id === sel.id;
          r.classList.toggle('selected', on);
          if (on) r.setAttribute('aria-current', 'true'); else r.removeAttribute('aria-current');
        }
      };
      paint();
      holder.append(bar, box);
      return data;
    }
    if (sel.auto || !sel.id) { sel.id = String(data.items[0].id); sel.auto = false; }
    const cards = h('div', { class: 'stack', 'data-part': 'task-cards' });
    sel.paintList = () => {
      for (const c of cards.children) {
        const on = c.dataset.id === sel.id;
        c.classList.toggle('selected', on);
        if (on) c.setAttribute('aria-current', 'true'); else c.removeAttribute('aria-current');
      }
    };
    for (const item of data.items) {
      const running = data.activeJobs[item.id];
      const triaging = data.triageJobs[item.id];
      cards.append(h('button', {
        type: 'button', class: 'card inbox-card task-card', 'data-id': String(item.id),
        onclick: () => select(item.id),
      },
      h('div', { class: 'inbox-head' },
        h('span', { class: 'inbox-id' }, `#${item.id}`),
        running ? badge('running', 'info') : null,
        item.inPool ? badge(`pool #${item.poolPosition}`, 'info') : null),
      h('div', { class: 'inbox-title' }, item.title),
      h('div', { class: 'row', style: 'margin-top:.25rem' }, triageBadges(item)),
      triageJobBadge(triaging)));
    }
    holder.append(cards);
    sel.paintList();
    holder.append(pager(data, query, load));
    return data;
  }

  // The 5 s poll runs only while a run or a triage job is active, and ends when none is.
  let stopped = false;
  const syncPoll = data => {
    const active = !stopped && !!data && (data.status.busy || Object.values(data.triageJobs).some(j => j.isActive));
    if (active && !timer) timer = setInterval(() => load().catch(() => {}), 5000);
    else if (!active && timer) { clearInterval(timer); timer = null; }
  };
  const loadAndSync = load;
  load = async () => { const data = await loadAndSync(); syncPoll(data); return data; };

  sel.reloadList = () => load().catch(() => {});
  const data = await load();
  return () => { stopped = true; if (timer) clearInterval(timer); timer = null; clearTimeout(debounce); };
}

async function start(button, { key }, item, reload) {
  const ok = await ask({
    title: `Start task ${item.id}?`,
    body: [h('p', {}, item.title), h('p', { class: 'muted' }, 'The agent works in a separate checkout and ends with a draft. Nothing is merged: a person decides.')],
    confirm: 'Start',
  });
  if (!ok) return;
  await busy(button, async () => {
    try { await post(`${base(key)}/tasks/${encodeURIComponent(item.id)}/start`); toast('Started. Follow it on the Runs page.'); await reload(); }
    catch (e) { toast(e.message, true); }
  });
}

async function toPool(button, { key }, item, reload) {
  await busy(button, async () => {
    try { await post(`${base(key)}/pool`, { id: item.id }); toast('Added to the pool.'); await reload(); }
    catch (e) { toast(e.message, true); }
  });
}

function triageJobBadge(job) {
  if (!job) return null;
  if (job.isActive) return h('div', { class: 'row', style: 'margin-top:.25rem' }, badge('triage running', 'info'));
  if (job.status === 'failed') return h('div', { class: 'small', style: 'margin-top:.25rem' }, badge('last triage failed', 'bad'), ' ', h('span', { class: 'muted' }, job.message || 'See the job log.'));
  return null;
}

/** One compact toolbar: title and counts, search, Refresh, Add, the run chip; the filter chips sit in a row directly under it. */
function toolbar(ctx, data, query, load, search, add) {
  const go = () => load().catch(e => toast(e.message, true));
  const hasTasks = data.counts.all > 0;
  const run = data.status.busy
    ? h('a', { class: 'chip run tb-run', href: pipelineHref(ctx.key, true), title: `A run is active (${data.status.owner}). Follow it on the Pipeline page.` },
      h('span', { class: 'dot' }), 'Run active')
    : null;
  return h('div', { class: 'tasks-head', 'data-part': 'tasks-head' },
    h('div', { class: 'tasks-toolbar', 'data-part': 'tasks-toolbar' },
      h('div', { class: 'tb-title' }, h('h1', {}, 'Tasks'), h('span', { class: 'muted tb-counts' }, `${data.counts.all} open`)),
      h('div', { class: 'tb-controls' },
        search,
        run,
        h('button', { type: 'button', class: 'tb-btn', onclick: go }, 'Refresh'),
        data.localTasks ? groupMenu(ctx, go) : null,
        data.localTasks ? h('button', { class: 'primary tb-btn', type: 'button', onclick: add }, '+ Add a task') : null)),
    hasTasks ? h('div', { class: 'tb-filters', 'data-part': 'task-filters', role: 'group', 'aria-label': 'Filter tasks' }, STATES.map(([value, label, count]) => h('button', {
      type: 'button', class: `tb-chip${query.state === value ? ' active' : ''}`, 'aria-pressed': String(query.state === value),
      onclick: () => { query.state = value; query.page = 1; go(); },
    }, label, h('span', { class: 'tb-chip-count' }, String(data.counts[count]))))) : null);
}

/** The "Group" menu of the toolbar: group the ungrouped tasks by title scope (with a preview) and undo the last grouping. */
function groupMenu(ctx, reload) {
  const { key } = ctx;
  const menu = h('details', { class: 'tb-menu', 'data-part': 'group-menu' });
  const close = () => { menu.open = false; };
  menu.append(h('summary', { class: 'tb-btn' }, 'Group'),
    h('div', { class: 'tb-menu-list card stack' },
      h('button', { type: 'button', onclick: async () => { close(); await groupAutomatically(key, reload); } }, 'Group automatically'),
      h('button', { type: 'button', onclick: async () => {
        close();
        try { const r = await post(`${base(key)}/tasks/grouping/undo`); toast(`Grouping undone: ${r.restored} tasks restored.`); await reload(); }
        catch (e) { toast(e.message, true); }
      } }, 'Undo last grouping')));
  return menu;
}

/** Shows the proposal (nothing is changed yet); applies the groups with their edited names only after the person confirms. */
export async function groupAutomatically(key, reload) {
  let preview;
  try { preview = await get(`${base(key)}/tasks/grouping`); } catch (e) { toast(e.message, true); return; }
  if (!preview.groups.length) { toast('Every task is already in a group.'); return; }
  const rows = preview.groups.map(g => {
    const name = h('input', { type: 'text', value: g.name, maxlength: 300, 'aria-label': `Name of the group ${g.name}`, 'data-part': 'group-name' });
    const view = h('div', { class: 'card stack', 'data-part': 'group-proposal' },
      h('div', { class: 'row between' }, name, h('span', { class: 'muted' }, `${g.count} ${g.count === 1 ? 'task' : 'tasks'}`)),
      h('ul', { class: 'small muted' }, g.titles.map(t => h('li', {}, t)), g.count > g.titles.length ? h('li', {}, `and ${g.count - g.titles.length} more`) : null));
    return { g, name, view };
  });
  const ok = await ask({
    title: 'Group tasks automatically',
    body: [h('p', { class: 'muted' }, 'Only tasks that are not in a group yet are moved. You can rename the groups. Nothing changes until you confirm.'), ...rows.map(r => r.view)],
    confirm: 'Create groups',
  });
  if (!ok) return;
  try {
    const r = await post(`${base(key)}/tasks/grouping`, { groups: rows.map(x => ({ name: x.name.value, taskIds: x.g.taskIds })) });
    toast(`${r.moved} tasks grouped.`);
    await reload();
  } catch (e) { toast(e.message, true); }
}

function pager(data, query, load) {
  const pages = Math.max(1, Math.ceil(data.total / data.pageSize));
  const go = page => { query.page = page; load().catch(e => toast(e.message, true)); };
  const first = (data.page - 1) * data.pageSize + 1;
  return h('div', { class: 'row between' },
    h('span', { class: 'muted small' }, `${first}-${Math.min(data.total, first + data.items.length - 1)} of ${data.total}`),
    pages > 1 ? h('div', { class: 'row' },
      h('button', { type: 'button', disabled: data.page <= 1, onclick: () => go(data.page - 1) }, 'Previous'),
      h('span', { class: 'muted small' }, `Page ${data.page} of ${pages}`),
      h('button', { type: 'button', disabled: data.page >= pages, onclick: () => go(data.page + 1) }, 'Next')) : null);
}

/**
 * Starts the triage of one task and follows its job until it ends, then tells the person how it went:
 * the error text when it failed. Used by the task list, the task page and Needs a person.
 */
export async function startTriage(button, key, id, after) {
  const label = button.textContent;
  await busy(button, async () => {
    try {
      let job = await post(`${base(key)}/tasks/${encodeURIComponent(id)}/triage`);
      toast('Triage is running. This takes a minute or two.');
      button.textContent = 'Triaging…';
      while (job.isActive) {
        await new Promise(r => setTimeout(r, 2000));
        job = (await get(`${base(key)}/jobs/${encodeURIComponent(job.id)}`)).job;
      }
      if (job.status === 'succeeded') toast('Triage done.');
      else toast(`Triage failed: ${job.message || 'see the job log'}`, true);
    } catch (e) { toast(e.message, true); }
    finally { button.textContent = label; }
    if (after) await after();
  });
}

function triage(button, { key }, item, reload) {
  return startTriage(button, key, item.id, reload);
}

function showAddForm(ctx, holder, reload) {
  const title = h('input', { type: 'text', maxlength: 300, required: true });
  const body = h('textarea', { rows: 6, placeholder: 'What should change, and how will you know it works?' });
  const labels = h('input', { type: 'text', placeholder: 'optional, comma separated' });
  const form = h('form', { class: 'card stack' },
    h('h2', {}, 'New task'),
    field('Title', title),
    field('Description', body, 'The agent reads this text. Say what done looks like: it makes triage and the gate far more reliable.'),
    field('Labels', labels),
    h('div', { class: 'row' },
      h('button', { class: 'primary', type: 'submit' }, 'Add task'),
      h('button', { type: 'button', onclick: () => form.remove() }, 'Cancel')));
  form.addEventListener('submit', async ev => {
    ev.preventDefault();
    try {
      await post(`${base(ctx.key)}/tasks`, { title: title.value, body: body.value, labels: labels.value.split(',').map(s => s.trim()).filter(Boolean) });
      toast('Task added.');
      await reload();
    } catch (e) { toast(e.message, true); }
  });
  holder.children[0].after(form);
  title.focus();
}

function triageSection(key, task, detail, reload) {
  const tr = detail.triage;
  const job = detail.triageJob;
  const failed = job && job.status === 'failed' && (!tr || new Date(job.createdAt) > new Date(tr.triagedAt));
  return h('section', { class: 'card stack' },
    h('div', { class: 'row between' }, h('h2', {}, 'Triage'),
      task.closed ? null : h('button', { type: 'button', class: tr && !tr.stale ? 'ghost' : '', disabled: job?.isActive, onclick: ev => startTriage(ev.currentTarget, key, task.id, reload) }, tr ? 'Triage again' : 'Triage')),
    job?.isActive ? h('p', {}, badge('triage running', 'info'), ' Reload in a moment to see the result.') : null,
    failed ? h('div', { class: 'banner bad' }, `The last triage failed: ${job.message || 'see the job log'}`) : null,
    tr
      ? [h('div', { class: 'row' },
        badge(tr.label, tr.label === 'agent-ready' ? 'ok' : 'warn'),
        badge(`${tr.risk} risk`, tr.risk === 'high' ? 'bad' : ''),
        tr.stale ? badge('stale: text changed since triage', 'warn') : null,
        h('span', { class: 'muted small' }, `triaged ${ago(tr.triagedAt)}`)),
      h('p', { class: 'prewrap' }, tr.reason)]
      : h('p', { class: 'muted' }, 'Not triaged yet. Triage tells you whether the agent can do this alone or a person must decide first.'));
}

/**
 * The selected task in the shared detail panel (D-036), opened on its Task tab. The Pipeline and System diff tabs show
 * when the task has a run; the card comes from the list already loaded, the steps from one small read.
 */
async function renderTaskPanel(ctx, sel, changed) {
  const { view, key } = ctx;
  const id = String(sel.id);
  let item = ((sel.data && sel.data.items) || []).find(i => String(i.id) === id);
  let card = item && sel.data.cards ? sel.data.cards[id] || null : null;
  if (!item) {
    // Opened by address beyond the page of the list that is loaded: read this one task and its card.
    try { const one = await get(`${base(key)}/tasks/${encodeURIComponent(id)}/card`); item = one.item; card = one.card; }
    catch { item = { id, title: `Task ${id}` }; card = null; }
  }
  const taskBody = h('div', { class: 'stack' });
  const state = { tab: null };
  let steps = null;
  let question = null;
  const reload = async () => { await changed?.(); };
  const paint = () => {
    if (String(sel.id) !== id) return;
    if (state.tab === 'progress' && !question && needsAnswer(item, card)) {
      question = { element: null };
      questionBlock(key, item, reload).then(q => { question = q; paint(); }).catch(e => toast(e.message, true));
    }
    clear(view).append(detailPanel(key, item, card, state, paint, [], reload, steps, question && question.element, { from: 'tasks', taskTab: taskBody, hash: null }));
  };
  paint();
  await renderDetail({ ...ctx, view: taskBody }, id, changed, { inPanel: true });
  try { steps = await get(`${base(key)}/tasks/${encodeURIComponent(id)}/steps`); } catch { steps = null; }
  // Repaint only when the steps show: on the Pipeline tab, or a running step that adds it. The Task tab keeps its form.
  if (steps && ((state.tab && state.tab !== 'task') || (steps.live && !card))) paint();
}

export async function renderDetail(ctx, id, changed, { inPanel = false } = {}) {
  const { view, key } = ctx;
  const holder = h('div', { class: 'stack' });
  view.append(holder);
  const number = Number(id);

  async function load() {
    let detail;
    try { detail = await get(`${base(key)}/tasks/${number}`); }
    catch (e) {
      clear(holder);
      if (TRACKER_NOTE.test(e.message)) {
        // Tracker task: the workspace has no copy of it. This is information, not an error.
        holder.append(h('div', { class: 'card stack', 'data-part': 'tracker-empty' },
          h('p', { class: 'task-note muted', role: 'note' }, e.message),
          emptyState(`Task #${number} lives in the tracker, so its text and history are not shown here. Open it in the tracker to read or edit it, or triage it or add it to the pool from the task list.`, null, 'No detail here')));
      } else holder.append(h('div', { class: 'banner bad' }, e.message));
      return;
    }
    const t = detail.task;
    const title = h('input', { type: 'text', value: t.title, maxlength: 300 });
    const body = h('textarea', { rows: 8 }); body.value = t.body;
    const labels = h('input', { type: 'text', value: t.labels.join(', ') });
    const comment = h('textarea', { rows: 3, placeholder: 'Write a comment' });
    clear(holder);
    holder.append(
      h('div', { class: 'page-head' },
        // In the shared panel the number and title are its own header, so they are not repeated here.
        h('div', {}, inPanel ? null : h('h1', {}, `#${t.number} ${t.title}`),
          h('p', {}, badge(t.state, t.closed ? '' : 'ok'), ' ', `added by ${t.author} ${ago(t.createdAt)}`)),
        h('div', { class: 'row' },
          t.closed ? null : h('button', { type: 'button', onclick: async ev => { await busy(ev.currentTarget, async () => { try { await post(`${base(key)}/tasks/${encodeURIComponent(t.number)}/start`); toast('Started.'); } catch (e) { toast(e.message, true); } }); } }, 'Start'),
          t.closed ? null : h('button', { type: 'button', onclick: async () => { try { await post(`${base(key)}/pool`, { id: t.id }); toast('Added to the pool.'); } catch (e) { toast(e.message, true); } } }, 'Add to pool'),
          h('button', { type: 'button', class: t.closed ? '' : 'danger', onclick: async () => {
            try { await post(`${base(key)}/tasks/${t.number}/${t.closed ? 'reopen' : 'close'}`); await load(); } catch (e) { toast(e.message, true); }
          } }, t.closed ? 'Reopen' : 'Close task'))),
      triageSection(key, t, detail, load),
      h('form', { class: 'card stack', onsubmit: async ev => {
        ev.preventDefault();
        try { await put(`${base(key)}/tasks/${t.number}`, { title: title.value, body: body.value, labels: labels.value.split(',').map(s => s.trim()).filter(Boolean) }); toast('Saved. Triage is now stale: triage again.'); await load(); }
        catch (e) { toast(e.message, true); }
      } },
        h('h2', {}, 'Text'), field('Title', title), field('Description', body), field('Labels', labels),
        h('div', {}, h('button', { class: 'primary', type: 'submit' }, 'Save changes'))),
      h('section', { class: 'card' }, h('h2', {}, 'Comments'),
        detail.comments.length ? detail.comments.map(c => h('div', { class: 'comment' }, h('div', { class: 'who' }, `${c.author} · ${ago(c.createdAt)}`), h('div', { class: 'body' }, c.body))) : h('p', { class: 'muted' }, 'No comments yet.'),
        h('div', { class: 'stack' }, comment, h('button', { type: 'button', onclick: async () => {
          try { await post(`${base(key)}/tasks/${t.number}/comments`, { text: comment.value }); await load(); } catch (e) { toast(e.message, true); }
        } }, 'Add comment'))),
      h('section', { class: 'card' }, h('h2', {}, 'History'),
        detail.history.length ? h('ul', { class: 'stack', style: 'padding-left:1.1rem;margin:0' }, detail.history.map(e => h('li', {}, `${e.summary} `, h('span', { class: 'muted small' }, ago(e.createdAt)), e.detail ? h('div', { class: 'muted small prewrap' }, e.detail) : null))) : h('p', { class: 'muted' }, 'Nothing yet.')));
    // Only a change made here (save, close, comment, triage) refreshes the list; the first paint must not.
    if (changed && !first) changed();
  }
  let first = true;
  await load();
  first = false;
}
