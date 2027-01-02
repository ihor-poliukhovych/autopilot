import * as api from './api.js';
import { get, post, put } from './api.js';
import { releaseUrl, runReleaseControl, releaseBranch } from './release.js';
import { ensureStepRegistry } from './stepnames.js';
import { h, clear, append, toast, badge, ago, field, emptyState, busy, ask, liveIndicator, mountLive, svgIcon } from './dom.js';
import { detailSlots } from './taskdetails.js';
import { filterChip } from './ui.js';
import { btn } from './buttons.js';
import { modelPanel } from './modelpanel.js';
import { defaultFilter, isChanged, isFiltered, taskEntries, keptIds, chipOptions, pruneTree, sortNodes, plainLabels, dependsOn } from './tasks-filter.js';
import { expandedStore, findNode, isUngrouped } from './tree.js';
import { parseEditRoute, renderShell, shellOptions } from './taskedit.js';
import { taskActions } from './taskedit-actions.js';
import { detailPanel, hasPipeline, needsAnswer, questionBlock, replaceHash, revealPanel, runningOf, poolStateOf, phoneWidth, listNavigation, allTasksLink } from './pipeline.js';
import { descriptionNodes, imageInput } from './attachments.js';
import { parseAcceptance, composeBody, acceptanceField, acceptanceBlock, criteriaList } from './acceptance.js';
import { descriptionParts, statesOf } from './descsections.js';
import { commentsSection } from './taskcomments.js';
import { renderMarkdownNodes } from './markdown.js';
import { runTriageQueue } from './tasks-triage.js';
import { detailedDescription } from './taskedit-triage.js';
import { closeMergedButton } from './closemerged.js';
import { renderTable, treeRows, triagePill, labelClass, dayTime } from './tasks-table.js';
import { writableHint } from './writablehint.js';
import { githubIssue } from './taskedit-lock.js';
import { takeNewTask } from './newtaskrequest.js';
import { queuePlace, takeEditRequest, moreMenu, undoToast } from './nextbar.js';
import { groupModel, selectModel } from './tasks-actions.js';

const TRACKER_NOTE = /live in its tracker/i;
// A namespace call: the tests' small api.js fakes do not all have del.
const del = (...a) => api.del(...a);
const base = key => `/projects/${encodeURIComponent(key)}`;

/**
 * The task table takes the whole page (up to 1440px, centred). Opening a task (#/p/key/tasks/ID or a click on a row)
 * narrows the table to a list on the left and shows the shared panel on the right; its ✕ goes back to the table.
 */
export async function render(ctx) {
  ensureStepRegistry(get); // the step names and aliases come from the server (Core registry)
  const right = h('div', { class: 'app-right open', 'data-part': 'task-detail' });
  const left = h('div', { class: 'app-left stack', 'data-part': 'task-list' });
  const sel = { id: ctx.rest[0] ? String(ctx.rest[0]) : null, paintList: () => {}, loadDetail: async () => {} };
  const editing = parseEditRoute(ctx.rest).edit;
  const layout = h('div', { class: 'app-layout tasks-layout', 'data-page': 'tasks' }, left, right);
  if (editing) layout.className += ' split';
  // The stats and the filter row span the page above the list and the panel.
  const top = h('div', { class: 'tasks-top', 'data-part': 'tasks-top' });
  const paintLayout = () => { layout.classList.toggle('has-detail', !!sel.id); top.classList.toggle('has-detail', !!sel.id); };
  paintLayout();
  ctx.view.append(top, layout);
  const listHash = `#/p/${encodeURIComponent(ctx.key)}/tasks`;
  // Up to 900px the open task is its own history entry: back and "All tasks" show the same list where it was left.
  const nav = listNavigation({ listHash, onList: () => select(null) });

  const select = async id => {
    const wasNarrow = !!sel.id;
    sel.id = id === null ? null : String(id);
    // Before the layout changes: hiding the list moves the page, and the place to come back to would be lost.
    if (sel.id) nav.open(`${listHash}/${encodeURIComponent(sel.id)}`, sel.id); else replaceHash(listHash);
    paintLayout();
    // The narrow list has other rows than the table: draw them again when the list changes shape.
    if (wasNarrow !== !!sel.id && sel.data && sel.repaint) sel.repaint(); else sel.paintList();
    await sel.loadDetail();
    // The panel shows at the top of its column; a task picked far down the list scrolls the page up to it (D-083).
    if (sel.id) { revealPanel(right); nav.shown(right); } else nav.closed(() => left.querySelectorAll('.tt-item'));
  };
  sel.loadDetail = async () => {
    clear(right);
    if (!sel.id) return;
    right.append(allTasksLink(listHash, () => nav.back()));
    if (editing && String(sel.id) === String(parseEditRoute(ctx.rest).id)) {
      const opts = await shellOptions(ctx.key, sel.id, get, { actions: taskActions(ctx.key), imageProject: ctx.key, onBack: () => nav.back() });
      right.append(renderShell(sel.id, opts));
      return;
    }
    const box = h('div', { class: 'stack' });
    right.append(box);
    await renderTaskPanel({ ...ctx, view: box }, sel, () => sel.reloadList?.());
  };
  sel.open = select;
  sel.close = () => nav.back();
  const stop = await renderList({ ...ctx, view: left, head: top }, sel, select);
  await sel.loadDetail();
  return () => { nav.stop(); if (typeof stop === 'function') stop(); };
}

function descendantIds(node, out = new Set()) {
  for (const c of node.children || []) { out.add(c.id); descendantIds(c, out); }
  return out;
}

function allGroups(nodes, out = []) {
  for (const n of nodes) if (n.counts && !isUngrouped(n)) { out.push(n); allGroups(n.children, out); }
  return out;
}

/**
 * The Task tab of the shared panel (D-036) on both pages: a group shows its description, progress, buttons and the
 * tasks inside it; any other task shows its detail. `tree` is read when the page has none (the Pipeline page);
 * `open(id)` opens a linked task or a task of the group in the same panel.
 */
export async function renderTaskTab(ctx, id, changed, { tree = null, open = null, items = null } = {}) {
  const t = tree || await get(`${base(ctx.key)}/tasks/tree`).catch(() => []);
  const group = findNode(t || [], id);
  // After a change inside the group (a new task or sub-group, a move) the tab is drawn again from a fresh tree.
  const again = async () => { await changed?.(); clear(ctx.view); await renderTaskTab(ctx, id, changed, { open }); };
  if (group && group.counts && !isUngrouped(group)) return renderGroupPanel(ctx, group, t, open || (() => {}), again, items);
  return renderDetail(ctx, id, changed, { inPanel: true, titles: treeTitles(t), open });
}

/** The word and class of a group's child row: its state on the right of the row. */
const groupChildState = ch => (ch.closed || ch.status === 'done') ? ['merged', 'is-merged']
  : ch.ready ? ['ready', 'is-ready']
  : ch.status === 'needs you' ? ['waits on you', 'is-waits']
  : ch.status === 'in progress' ? ['running', 'is-running']
  : ['not triaged', 'is-idle'];

/**
 * A group's Task tab: description, progress, direct children and the group's row (the panel shows number and title). The row
 * has one blue next step for the group and ⋯ with the rest (groupModel). `items` are the list items of the page; the
 * Pipeline page has none, so the panel reads the list once.
 */
async function renderGroupPanel(ctx, group, tree, select, changed, items = null) {
  const { view, key } = ctx;
  const holder = h('div', { class: 'stack group-panel', 'data-part': 'group-detail' });
  view.append(holder);
  const c = group.counts;
  const total = c.done + c.inProgress + c.needsYou + c.notStarted;
  let description = '';
  try { description = (await get(`${base(key)}/tasks/${group.id}`)).task.body || ''; }
  catch (e) { toast(e.message, true); }
  const list = items || ((await get(`${base(key)}/tasks`).catch(() => null)) || {}).items || [];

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
    const images = body ? imageInput(body, { key }) : null;
    const f = h('form', { class: 'card stack' },
      h('h3', {}, heading), field('Title', title), body ? field('Description', body) : null, images,
      h('div', { class: 'row' }, h('button', { class: 'bt p', type: 'submit' }, 'Add'), h('button', { type: 'button', class: 'bt', onclick: () => clear(form) }, 'Cancel')));
    f.addEventListener('submit', async ev => {
      ev.preventDefault();
      await images?.settled();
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
    form.append(h('div', { class: 'card row' }, picker, h('button', { type: 'button', class: 'bt', onclick: () => clear(form) }, 'Cancel')));
  };

  // Read only: the summary of a pool run for this group. It adds nothing and starts nothing; there is only Cancel.
  let runRelease = null;
  const openRunSummary = async () => {
    clear(form);
    let s;
    try { s = await get(`${base(key)}/pool/group/${encodeURIComponent(group.id)}/summary`); }
    catch (e) { toast(e.message, true); return; }
    const st = s.settings;
    // "Propose links": one read-only planner run; each proposal is a checkbox, and only the checked ones are added on Confirm.
    proposals = [];
    const proposalBox = h('div', { class: 'stack', 'data-part': 'link-proposals' });
    const proposeLinks = async button => {
      await busy(button, async () => {
        clear(proposalBox);
        proposals = [];
        const url = `${base(key)}/pool/group/${encodeURIComponent(group.id)}/link-plan`;
        let r;
        try {
          const { token } = await post(url, {});
          r = await get(`${url}/${encodeURIComponent(token)}`);
          while (r.state === 'running') {
            await new Promise(done => setTimeout(done, 1500));
            r = await get(`${url}/${encodeURIComponent(token)}`);
          }
        } catch (e) { toast(e.message, true); return; }
        if (r.state === 'failed') { proposalBox.append(h('p', { class: 'muted', 'data-part': 'link-error' }, `The planner gave no answer: ${r.error}`)); return; }
        if (!r.links.length && !r.refused.length) proposalBox.append(h('p', { class: 'muted', 'data-part': 'link-none' }, "No task needs another one's code. Nothing to link."));
        for (const link of r.links) {
          const box = h('input', { type: 'checkbox', checked: true, 'data-link': `${link.task}>${link.dependsOn}`, 'aria-label': `Task ${link.task} depends on task ${link.dependsOn}` });
          proposals.push({ link, box });
          proposalBox.append(h('label', { class: 'row link-proposal' }, box,
            h('span', {}, h('strong', {}, `#${link.task} depends on #${link.dependsOn}`), ' ', h('span', { class: 'muted' }, link.reason))));
        }
        for (const link of r.refused) {
          proposalBox.append(h('p', { class: 'muted link-refused', 'data-part': 'link-refused' }, `Refused: #${link.task} depends on #${link.dependsOn}. ${link.why}`));
        }
      });
    };
    const row = (label, value) => h('div', { class: 'row' }, h('span', { class: 'muted' }, label), h('span', { 'data-field': label }, String(value)));
    // A run of a named release has its own integration branch, so the group branch is not the one it uses.
    const branchCell = h('span', { 'data-field': 'Integration branch' });
    const drawBranch = () => {
      const from = runRelease ? releaseBranch(key, runRelease.value()) : null;
      branchCell.textContent = !s.integrationBranch ? 'none (integration is off)'
        : from ? `the integration branch of release ${runRelease.value()} (from ${from})` : s.integrationBranch;
    };
    runRelease = runReleaseControl(key, () => drawBranch());
    drawBranch();
    form.append(h('section', { class: 'card stack', 'data-part': 'group-run-summary' },
      h('h3', {}, `Run pool for group #${s.groupId}`),
      row('Tasks', s.taskCount), row('Open', s.openCount), row('Done', s.doneCount),
      row('Estimated agent runs', s.estimatedAgentRuns),
      runRelease ? h('div', { class: 'row' }, h('span', { class: 'muted' }, 'Release'), runRelease.element) : null,
      h('div', { class: 'row' }, h('span', { class: 'muted' }, 'Integration branch'), branchCell),
      row('Agents at once', st.concurrency), row('Retries', st.retries), row('Overlap', st.overlap),
      row('Without a person', st.unattended ? 'yes' : 'no'),
      row('Stops at usage', `${st.stopAtUsagePercent}% (not active: no usage source)`),
      row('Daily agent runs', st.maxAgentRuns ?? 'no limit'),
      s.message ? h('p', { class: 'muted', 'data-part': 'group-run-message' }, s.message) : null,
      group.readOnly || s.openCount < 2 ? null : h('div', { class: 'row' },
        h('button', { type: 'button', class: 'bt', 'data-action': 'propose-links', onclick: ev => proposeLinks(ev.currentTarget) }, 'Propose links')),
      proposalBox,
      h('div', { class: 'row' },
        h('button', { type: 'button', class: 'bt p', 'data-action': 'confirm-group-run', onclick: confirmRun }, 'Confirm'),
        h('button', { type: 'button', class: 'bt', 'data-action': 'cancel-group-run', onclick: () => clear(form) }, 'Cancel'))));
  };

  // Only this click adds the open tasks to the pool and starts it; the server checks idle and pause like Run pool.
  let proposals = [];
  const confirmRun = async () => {
    try {
      const checked = proposals.filter(p => p.box.checked).map(p => p.link);
      if (checked.length) {
        const r = await post(`${base(key)}/pool/group/${encodeURIComponent(group.id)}/links`, { links: checked });
        for (const x of r.refused || []) toast(`Link #${x.task} to #${x.dependsOn} was refused: ${x.why}`, true);
      }
      await post(`${base(key)}/pool/group/${encodeURIComponent(group.id)}/run`, runRelease ? { release: runRelease.value() } : {});
      toast('Pool started for this group.');
      clear(form);
    } catch (e) { toast(e.message, true); }
  };

  // "Open the final PR" exists only when the pool merges into an integration branch; the pool settings say so.
  const total0 = c.done + c.inProgress + c.needsYou + c.notStarted;
  let integration = true;
  if (total0 > 0 && c.done === total0) {
    const status = await get(`${base(key)}/pool/status`).catch(() => null);
    if (status && status.settings && status.settings.integrationEnabled === false) integration = false;
  }
  const model = groupModel(group, list, { integration, canMove: targets.length > 0, readOnly: !!group.readOnly });
  const act = async (action, button) => {
    switch (action) {
      case 'new-task': return openForm('New task in this group', true, createIn);
      case 'new-subgroup': return openForm('New sub-group', false, t => createIn(t, ''));
      case 'run-pool-group': return openRunSummary();
      case 'move-group': return openMove();
      case 'add-ready': return busy(button, async () => {
        const ids = model.ready;
        try {
          for (const id of ids) await post(`${base(key)}/pool`, { id: String(id) });
          toast(ids.length === 1 ? `Task ${ids[0]} is in the pool.` : `${ids.length} tasks added to the pool.`);
        } catch (e) { toast(e.message, true); }
        await reload();
      });
      case 'final-pr': return busy(button, async () => {
        try {
          const r = await post(`${base(key)}/pool/integration/pr`);
          toast(`${r.draft === false ? 'PR' : 'Draft PR'} opened: ${r.url}`);
          if (r.url && globalThis.open) globalThis.open(r.url, '_blank', 'noopener');
        } catch (e) { toast(e.message, true); }
      });
      case 'close-group': {
        try { await post(`${base(key)}/tasks/${encodeURIComponent(group.id)}/close`); } catch (e) { toast(e.message, true); return undefined; }
        await reload();
        return undoToast(`Group #${group.id} closed.`, async () => {
          try { await post(`${base(key)}/tasks/${encodeURIComponent(group.id)}/reopen`); toast('Group reopened.'); await reload(); } catch (e) { toast(e.message, true); }
        });
      }
      case 'reopen-group':
        try { await post(`${base(key)}/tasks/${encodeURIComponent(group.id)}/reopen`); toast('Group reopened.'); await reload(); } catch (e) { toast(e.message, true); }
        return undefined;
      default: return undefined;
    }
  };

  holder.append(
    h('div', { class: 'row' }, h('span', { class: 'chip tree-kind' }, group.kind || 'group')),
    h('div', { class: 'card stack' },
      h('p', { class: 'prewrap group-description' }, description ? descriptionNodes(description, key, group.id) : 'No description.'),
      h('div', { class: 'row' },
        h('span', { class: 'tree-progress group-progress', role: 'progressbar', 'aria-valuemin': '0', 'aria-valuemax': String(total), 'aria-valuenow': String(c.done) },
          h('span', { class: 'tree-progress-fill', style: `width:${total ? Math.round(100 * c.done / total) : 0}%` })),
        h('span', { class: 'muted small' }, `${c.done} of ${total}`))),
    h('div', { class: 'row group-actions', 'data-part': 'group-actions' },
      model.primary ? h('button', { type: 'button', class: 'bt p', 'data-action': model.primary.action, onclick: ev => act(model.primary.action, ev.currentTarget) }, model.primary.label) : null,
      moreMenu(model.menu, act, { part: 'group-menu', title: 'More group actions' }),
      h('span', { class: 'muted small group-line', 'data-part': 'group-line' }, model.line)),
    form,
    h('section', { class: 'card stack', 'data-part': 'group-children' },
      h('h2', {}, 'Inside this group'),
      group.children.length ? null : h('p', { class: 'muted' }, 'Nothing in this group yet.'),
      group.children.map(ch => {
        const [word, cls] = groupChildState(ch);
        return h('button', { type: 'button', class: 'group-child', 'data-id': String(ch.id), onclick: () => select(ch.id) },
          h('span', { class: 'inbox-id' }, `#${ch.id}`),
          h('span', { class: 'tree-title' }, ch.title),
          h('span', { class: `group-state ${cls}`, 'data-part': 'group-child-state' }, word));
      }),
      group.readOnly ? null : h('button', { type: 'button', class: 'bt g group-child group-add', 'data-action': 'add-task-to-group', onclick: () => openForm('New task in this group', true, createIn) }, '+ Add a task to this group')));
}

// The segmented triage filter: plain words; a verdict from older rules is the small refresh mark of the row, not a segment.
const STATES = [['', 'All', 'all'], ['needs-human', 'Needs you', 'needsHuman'], ['agent-ready', 'Ready', 'agentReady'], ['not-triaged', 'Not triaged', 'notTriaged']];
const CHIPS = [['state', 'State'], ['triage', 'Triage'], ['step', 'Step'], ['label', 'Label'], ['parent', 'Parent']];
const PLUS = 'M6 1v10M1 6h10';
const LOUPE = 'M5.5 9.5a4 4 0 1 1 0-8 4 4 0 0 1 0 8zM8.5 8.5l3 3';

/**
 * The task list. The head is built once: the triage filter (each count is also a filter,
 * "In the pool" too), then quiet Select and View ▾ and an outlined "+ New task" (blue only while the list is empty); under it
 * one row of the shared filter chips, Clear, the search and "N of M". View ▾ holds Flat list, the Labels column and grouping. A load reads every open task and the tree; the chips, the search and the sort work on that copy,
 * so they send no request. Without a filter the table is the group tree; a filter keeps the groups of matching tasks.
 */
async function renderList(ctx, sel, select) {
  const { view, key } = ctx;
  const holder = h('div', { class: 'stack tasks-list' });
  view.append(holder);
  let timer = null;
  let stopped = false;
  let data = null;
  let tree = null;
  const filter = defaultFilter();
  let sort = { key: null, dir: 'asc' };
  const selected = new Set(); // ids of the checked task rows; survives a list reload
  const expanded = expandedStore(`autopilot.tasks.tree.${key}`); // collapsed groups, remembered in localStorage
  const viewKey = `autopilot.tasks.view.${key}`;
  let flat = false;
  try { flat = localStorage.getItem(viewKey) === 'flat'; } catch { /* no storage: the tree */ }
  // Select turns the checkboxes and the bulk bar on; Columns turns Labels on, remembered per project.
  const columnsKey = `autopilot.tasks.columns.${key}`;
  let selectMode = false;
  let showLabels = false;
  try { showLabels = JSON.parse(localStorage.getItem(columnsKey) || '{}').labels === true; } catch { /* no storage: Labels off */ }

  // One search input for the life of the list, so typing keeps its focus while the list repaints under it.
  const search = h('input', { type: 'search', class: 'tb-search', placeholder: '#id or words in the title', 'aria-label': 'Search tasks', maxlength: 100 });
  let debounce = null;
  const runSearch = () => { filter.q = search.value.trim(); paint(); };
  search.addEventListener('input', () => { clearTimeout(debounce); debounce = setTimeout(runSearch, 300); });
  search.addEventListener('keydown', ev => { if (ev.key === 'Enter') { clearTimeout(debounce); runSearch(); } });

  const go = () => load().catch(e => toast(e.message, true));
  const live = liveIndicator({ every: 5, onRefresh: () => load().catch(e => { live.beat(false); throw e; }) });
  const chips = Object.fromEntries(CHIPS.map(([k, label]) => [k, filterChip({ key: k, label, selected: filter[k], onChange: values => { filter[k] = values; paint(); } })]));
  const stats = h('div', { class: 'tb-stats', 'data-part': 'task-filters', role: 'group', 'aria-label': 'Filter tasks by triage' });
  const controls = h('div', { class: 'tb-controls' });
  const clearBtn = h('button', { type: 'button', class: 'bt g tb-btn tb-clear', hidden: true, onclick: () => clearFilter() }, 'Clear');
  const shown = h('span', { class: 'muted tb-shown' });
  const head = h('div', { class: 'tasks-head', 'data-part': 'tasks-head' },
    h('div', { class: 'tasks-toolbar', 'data-part': 'tasks-toolbar' }, stats, controls),
    h('div', { class: 'filters tb-filters', 'data-part': 'task-search' },
      CHIPS.map(([k]) => chips[k]), clearBtn,
      h('label', { class: 'tb-searchbox' }, svgIcon(LOUPE, 13, 13), search), shown));
  const notes = h('div', { class: 'stack' });
  const bar = h('div', { class: 'card row between bulk-bar', 'data-part': 'selection-bar', hidden: true });
  const box = h('div', { class: 'tt card', role: 'table', 'aria-label': 'Tasks', 'data-part': 'task-table' });
  const empty = h('div', {});
  (ctx.head || holder).append(head);
  holder.append(notes, bar, box, empty);

  function clearFilter() {
    Object.assign(filter, defaultFilter());
    search.value = '';
    for (const [k] of CHIPS) chips[k].choose(filter[k]);
    paint();
  }
  // One tab of the triage filter at a time: a triage value, or "In the pool" (the tasks in the pool queue).
  const pickTriage = value => {
    filter.pool = value === 'pool';
    filter.triage = value && value !== 'pool' ? [value] : [];
    chips.triage.choose(filter.triage);
    paint();
  };

  function paintHead() {
    const hasTasks = data.counts.all > 0;
    clear(stats);
    if (hasTasks) {
      const seg = h('div', { class: 'bt-seg', 'data-part': 'triage-segments' });
      for (const [value, label, count] of STATES) {
        const on = !filter.pool && (value ? filter.triage.length === 1 && filter.triage[0] === value : !filter.triage.length);
        seg.append(h('button', {
          type: 'button', class: `bt-seg-item tb-stat${on ? ' active' : ''}${value === 'needs-human' && data.counts[count] > 0 ? ' hot' : ''}`,
          'aria-pressed': String(on), onclick: () => pickTriage(value),
        }, label, h('span', { class: 'bt-c tb-stat-count' }, String(data.counts[count]))));
      }
      const pooled = data.items.filter(i => i.inPool).length;
      seg.append(h('button', {
        type: 'button', class: `bt-seg-item tb-stat tb-pool${filter.pool ? ' active' : ''}`, 'data-value': 'pool',
        'aria-pressed': String(!!filter.pool), title: 'Show only the tasks in the pool queue', onclick: () => pickTriage('pool'),
      }, 'In the pool', h('span', { class: 'bt-c tb-stat-count' }, String(pooled))));
      stats.append(seg);
    }
    clear(controls);
    if (hasTasks) controls.append(selectButton(), viewMenu());
    // "+ New task" is outlined; blue only while the list is empty, when adding a task is the one next step.
    if (data.localTasks) controls.append(closeMergedButton(ctx.key, load), btn({ label: 'New task', kind: hasTasks ? 'secondary' : 'primary', icon: 'plus', attrs: { class: 'tb-btn tb-new', 'aria-label': '+ New task' }, onclick: () => showAddForm(ctx, holder, load) }));
  }

  // The Select toggle (quiet): the same label whether on or off, only the pressed state changes; turning it off hides the checkboxes and the bar.
  function selectButton() {
    return btn({ label: 'Select', kind: 'text', icon: 'select', pressed: selectMode, attrs: { class: 'tb-btn tb-quiet tb-select', 'data-action': 'select-mode' }, title: 'Tick tasks to act on several at once',
      onclick: () => { selectMode = !selectMode; if (!selectMode) selected.clear(); paint(); } });
  }
  // View ▾ (quiet): how the list looks (Flat list, the Labels column; both remembered), then the grouping of local tasks.
  function viewMenu() {
    const menu = h('details', { class: 'tb-menu', 'data-part': 'view-menu' });
    const close = () => { menu.open = false; };
    const toggle = (label, on, cls, title, flip) => h('button', { type: 'button', role: 'menuitemcheckbox', class: `bt g tb-mi ${cls}`, 'aria-checked': String(on), 'aria-pressed': String(on), title,
      onclick: () => { close(); flip(); paint(); } }, h('span', { class: 'tb-tick', 'aria-hidden': 'true' }, on ? '✓' : ''), label);
    menu.append(h('summary', { class: 'bt g tb-btn tb-quiet', 'aria-label': 'View' }, 'View ▾'),
      h('div', { class: 'tb-menu-list card stack', role: 'menu' },
        toggle('Flat list', flat, 'tb-view', 'Show the tasks without their groups', () => {
          flat = !flat;
          try { localStorage.setItem(viewKey, flat ? 'flat' : 'tree'); } catch { /* ignore */ }
        }),
        toggle('Labels column', showLabels, 'tb-labels', 'Show the labels of each task', () => {
          showLabels = !showLabels;
          try { localStorage.setItem(columnsKey, JSON.stringify({ labels: showLabels })); } catch { /* not remembered */ }
        }),
        data.localTasks ? [
          h('div', { class: 'nb-sep', role: 'separator' }),
          h('button', { type: 'button', role: 'menuitem', class: 'bt g tb-mi', 'data-action': 'group-automatically', onclick: async () => { close(); await groupAutomatically(key, go); } }, 'Group automatically'),
          h('button', { type: 'button', role: 'menuitem', class: 'bt g tb-mi', 'data-action': 'undo-grouping', onclick: async () => {
            close();
            try { const r = await post(`${base(key)}/tasks/grouping/undo`); toast(`Grouping undone: ${r.restored} tasks restored.`); await go(); }
            catch (e) { toast(e.message, true); }
          } }, 'Undo last grouping')] : null));
    return menu;
  }

  // Triage again: the ticked tasks go through the triage queue one at a time; the bar shows "n of m".
  let queue = null;
  async function triageAgain(ids) {
    if (queue || !ids.length) return;
    queue = { done: 0, total: ids.length, failed: 0, stop: false };
    paintBar(sel.groups || []);
    let r;
    try {
      r = await runTriageQueue({ base: base(key), ids, isStopped: () => queue.stop || stopped,
        onProgress: p => { Object.assign(queue, p); paintBar(sel.groups || []); } });
    } catch (e) { toast(e.message, true); r = { done: queue.done, total: ids.length, failed: queue.failed, stopped: false }; }
    queue = null;
    if (stopped) return;
    selected.clear();
    const bad = r.failed ? `, ${r.failed} failed` : '';
    toast(r.stopped ? `Triage stopped after ${r.done} of ${r.total}${bad}.` : `Triage done for ${r.done} of ${r.total}${bad}.`, r.failed > 0);
    await load().catch(e => toast(e.message, true));
  }

  function paintBar(groups) {
    clear(bar);
    bar.hidden = !queue && !(selectMode && selected.size > 0);
    if (bar.hidden) return;
    if (queue) {
      bar.append(h('div', { class: 'stack bulk-progress', 'data-part': 'triage-progress', role: 'status' },
        h('div', { class: 'row between' },
          h('span', {}, h('b', {}, 'Triage again'), ` · ${queue.done} of ${queue.total}`),
          h('button', { type: 'button', class: 'bt g', 'data-action': 'stop-triage', disabled: queue.stop, onclick: () => { queue.stop = true; paintBar(groups); } }, queue.stop ? 'Stopping…' : 'Stop after this one')),
        h('span', { class: 'tree-progress', role: 'progressbar', 'aria-valuemin': '0', 'aria-valuemax': String(queue.total), 'aria-valuenow': String(queue.done) },
          h('span', { class: 'tree-progress-fill', style: `width:${Math.round(100 * queue.done / queue.total)}%` }))));
      return;
    }
    // One blue action that fits every ticked row, the rest in ⋯, a quiet Clear (selectModel).
    const byId = new Map(((data && data.items) || []).map(i => [String(i.id), i]));
    const model = selectModel([...selected].map(id => byId.get(String(id)) || null), { groups: groups.length > 0 && !!data.localTasks });
    const picker = h('select', { 'aria-label': 'Move to group', hidden: true },
      h('option', { value: '' }, 'Pick a group'),
      groups.map(g => h('option', { value: String(g.id) }, `#${g.id} ${g.title}`)));
    picker.addEventListener('change', () => { if (picker.value) moveTo([...selected], Number(picker.value)); });
    const each = async (ids, call, done) => {
      try { for (const id of ids) await call(id); toast(done(ids.length)); } catch (e) { toast(e.message, true); }
      // A failed reload keeps the list on screen; the action's own toast already told the result.
      await load().catch(() => {});
    };
    const act = (action, button) => {
      const ids = [...selected];
      switch (action) {
        case 'add-to-pool': return busy(button, () => each(ids, id => post(`${base(key)}/pool`, { id: String(id) }), n => (n === 1 ? 'Added to the pool.' : `${n} tasks added to the pool.`)));
        case 'remove-from-pool': return each(ids, id => del(`${base(key)}/pool/${encodeURIComponent(id)}`), n => (n === 1 ? 'Removed from the pool.' : `${n} tasks removed from the pool.`));
        case 'triage-again': return triageAgain(ids);
        case 'move': picker.hidden = false; picker.focus(); return undefined;
        default: return undefined;
      }
    };
    bar.append(
      h('span', { 'data-part': 'selection-count' }, model.say),
      h('div', { class: 'row' },
        picker,
        model.primary ? h('button', { type: 'button', class: 'bt p', 'data-action': model.primary.action, onclick: ev => act(model.primary.action, ev.currentTarget) }, model.primary.label) : null,
        moreMenu(model.menu, act, { part: 'selection-menu', title: 'More actions for the selected tasks' }),
        h('button', { type: 'button', class: 'bt g tb-quiet', 'data-action': 'clear-selection', onclick: () => { selected.clear(); paint(); } }, 'Clear')));
  }

  const moveTo = async (ids, parentId) => {
    try {
      for (const id of ids) await post(`${base(key)}/tasks/${encodeURIComponent(id)}/parent`, { parentId });
      selected.clear();
      toast(ids.length === 1 ? 'Task moved.' : `${ids.length} tasks moved.`);
      await load();
    // The error is already shown by the toast; a second failed reload would add nothing, so it is ignored.
    } catch (e) { toast(e.message, true); await load().catch(() => {}); }
  };
  const check = node => {
    const input = h('input', {
      type: 'checkbox', class: 'tree-check', 'aria-label': `Select #${node.id}`,
      onclick: ev => { ev.stopPropagation(); if (ev.currentTarget.checked) selected.add(String(node.id)); else selected.delete(String(node.id)); paintBar(sel.groups || []); },
    });
    input.checked = selected.has(String(node.id));
    return input;
  };

  // Draws the rows from the loaded copy: the chips, the search, the view and the sort apply here, without a request.
  function paint() {
    if (!data) return;
    paintHead();
    clear(empty);
    const cards = data.cards || {};
    const jobs = data.activeJobs || {};
    const byId = Object.fromEntries(data.items.map(i => [String(i.id), i]));
    const groups = [];
    const collect = ns => { for (const n of ns) if (n.counts && !isUngrouped(n)) { groups.push(n); collect(n.children); } };
    collect(tree || []);
    sel.groups = groups;
    const entries = taskEntries(tree || [], data.items);
    const options = chipOptions(entries, groups, cards, jobs);
    for (const [k] of CHIPS) chips[k].update(options[k]);
    const filtered = isFiltered(filter);
    const keep = keptIds(entries, filter, cards, jobs);
    clearBtn.hidden = !isChanged(filter);
    shown.textContent = entries.length ? (filtered ? `${keep.size} of ${entries.length}` : `${entries.length} tasks`) : '';
    box.hidden = false;
    if (!entries.length) {
      box.hidden = true;
      empty.append(h('div', { class: 'card' }, emptyState(data.localTasks ? 'Write down one thing you want done with "+ New task". It does not need to be perfect: triage tells you what is missing.' : 'No open work items were found in the tracker.', data.localTasks ? null : { label: 'Check the task source', href: `#/p/${encodeURIComponent(key)}/settings` }, data.localTasks ? 'No tasks yet' : 'Nothing to show')));
      paintBar(groups);
      return;
    }
    const closedCount = entries.filter(e => e.node && e.node.closed).length;
    if (closedCount === entries.length && !isChanged(filter)) {
      box.hidden = true;
      const one = closedCount === 1;
      const card = emptyState(`Nothing is open right now, so there is nothing to do here. ${one ? 'The 1 closed task is kept: show it to look back or to reopen it.' : `The ${closedCount} closed tasks are kept: show them to look back or to reopen one.`}`, null, 'All tasks are closed');
      card.setAttribute('role', 'status');
      const mark = card.querySelector('.icon');
      if (mark) mark.textContent = '✓';
      const show = btn({
        label: 'Show closed tasks', attrs: { 'data-action': 'show-closed' },
        onclick: () => { filter.state = ['closed']; chips.state.choose(['closed']); paint(); chips.state.button.focus(); },
      });
      show.append(h('span', { class: 'bt-c' }, String(closedCount)));
      card.append(show);
      empty.append(h('div', { class: 'card' }, card));
      paintBar(groups);
      return;
    }
    if (filtered && !keep.size) {
      box.hidden = true;
      empty.append(h('div', { class: 'card' }, emptyState('No task matches this filter.', { label: 'Clear the filter', onclick: clearFilter }, 'Nothing to show')));
      paintBar(groups);
      return;
    }
    // The flat list is every task without its groups; the tree keeps the groups (only those holding a match while filtered).
    const base0 = tree && tree.length ? tree : entries.map(e => ({ id: e.id, title: (e.node || e.item).title, children: [] }));
    const nodes = flat
      ? entries.filter(e => keep.has(e.id)).map(e => ({ ...(e.node || { id: e.item.id, title: e.item.title }), children: [] }))
      : filtered ? pruneTree(base0, keep) : base0;
    const rows = treeRows(sortNodes(nodes, sort, byId, cards, jobs), byId, expanded);
    renderTable(box, rows, {
      narrow: !!sel.id || phoneWidth(), cards, jobs, triageJobs: data.triageJobs || {}, expanded, nodes: tree || [], selectMode, showLabels,
      onSelect: select, onRepaint: paint, check, sort,
      onSort: next => { sort = next; paint(); },
      onMove: tree && data.localTasks ? (id, parentId) => moveTo([id], parentId) : null,
    });
    paintBar(groups);
    sel.paintList();
  }

  async function load() {
    const [list, t] = await Promise.all([get(releaseUrl(key, `${base(key)}/tasks`)), get(releaseUrl(key, `${base(key)}/tasks/tree`))]);
    data = list; tree = t;
    sel.data = data; // the detail panel takes the task's card from here, so selecting a task loads no list
    sel.tree = tree;
    clear(notes);
    if (!data.localTasks && !data.legacyTaskFiles) {
      notes.append(h('p', { class: 'muted small', 'data-part': 'tracker-note' }, 'Tasks come from the tracker; edit them there.'));
    }
    // The list is not live (the tracker could not be read): say why, as an error above the kept copies.
    if (data.trackerNotice) notes.append(h('div', { class: 'banner bad', role: 'alert', 'data-part': 'tracker-notice' }, data.trackerNotice));
    if (data.legacyTaskFiles) {
      notes.append(h('div', { class: 'banner' }, 'This project still has task files in its folder. Run ', h('code', {}, 'autopilot task import-files'), ' to move them into the workspace so you can edit them here.'));
    }
    paint();
    live.beat(true);
    return data;
  }

  sel.paintList = () => {
    for (const r of box.querySelectorAll('.tt-item')) {
      const on = !!sel.id && r.dataset.id === sel.id;
      r.classList.toggle('selected', on);
      if (on) r.setAttribute('aria-current', 'true'); else r.removeAttribute('aria-current');
    }
  };

  // The 5 s poll runs only while a run or a triage job is active, and ends when none is; the live indicator says which.
  const syncPoll = d => {
    const active = !stopped && !!d && (d.status.busy || Object.values(d.triageJobs).some(j => j.isActive));
    // A poll that fails is simply retried at the next tick, so the error is ignored.
    if (active && !timer) timer = setInterval(() => load().catch(() => {}), 5000);
    else if (!active && timer) { clearInterval(timer); timer = null; }
    live.classList.toggle('idle', !active);
  };
  const loadAndSync = load;
  load = async () => { const d = await loadAndSync(); syncPoll(d); return d; };

  sel.repaint = paint;
  // Crossing the phone width swaps the wide rows for the compact cards.
  const phoneQuery = globalThis.matchMedia ? globalThis.matchMedia('(max-width: 640px)') : null;
  const onPhone = () => { if (!stopped) paint(); };
  if (phoneQuery && phoneQuery.addEventListener) phoneQuery.addEventListener('change', onPhone);
  // A failed reload leaves the list as it is; the caller has nothing more to do with the error.
  sel.reloadList = () => load().catch(() => {});
  await load();
  // The command palette's "New task": open the form, with its title filled when the person typed one.
  const wanted = takeNewTask(key);
  if (wanted && data?.localTasks) showAddForm(ctx, holder, load, wanted.title);
  mountLive(live);
  return () => { stopped = true; if (phoneQuery && phoneQuery.removeEventListener) phoneQuery.removeEventListener('change', onPhone); if (timer) clearInterval(timer); timer = null; clearTimeout(debounce); live.stop(); };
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

/** Puts one task at the end of the pool queue. */
export async function addToPool(button, key, id, after) {
  await busy(button, async () => {
    try {
      await post(`${base(key)}/pool`, { id: String(id) });
      toast(`Task ${id} is in the pool.`);
    } catch (e) { toast(e.message, true); }
    if (after) await after();
  });
}

function showAddForm(ctx, holder, reload, presetTitle = '') {
  const title = h('input', { type: 'text', maxlength: 300, required: true, value: presetTitle.slice(0, 300) });
  const body = h('textarea', { rows: 6, placeholder: 'What should change, and how will you know it works?' });
  const labels = h('input', { type: 'text', placeholder: 'optional, comma separated' });
  const images = imageInput(body, { key: ctx.key });
  const at = acceptanceField();
  let adding = false;
  const form = h('form', { class: 'card stack', 'data-part': 'new-task-form' },
    h('h2', {}, 'New task'),
    field('Title', title),
    field('Description', body, 'The agent reads this text. Say what done looks like: it makes triage and the gate far more reliable.'),
    images,
    at.label,
    field('Labels', labels),
    h('div', { class: 'row' },
      h('button', { class: 'bt p', type: 'submit' }, 'Add task'),
      h('button', { type: 'button', class: 'bt', onclick: () => form.remove() }, 'Cancel')));
  form.addEventListener('submit', async ev => {
    ev.preventDefault();
    if (adding) return; // a second press while the task is being added must not add it again
    adding = true;
    const submit = form.querySelector('button[type="submit"]');
    if (submit) submit.disabled = true;
    try {
      await images.settled();
      const made = await post(`${base(ctx.key)}/tasks`, { title: title.value, body: composeBody(body.value, at.input.value), labels: labels.value.split(',').map(s => s.trim()).filter(Boolean) });
      // Added: the form is cleared and closed, the toast stays; a new task starts from an empty form.
      title.value = ''; body.value = ''; labels.value = ''; at.input.value = '';
      form.remove();
      toast(made && made.createdInSource ? made.message : 'Task added.');
      await reload();
    } catch (e) { toast(e.message, true); if (submit) submit.disabled = false; }
    finally { adding = false; }
  });
  writableHint(form, ctx.key, [title, body]);
  holder.children[0].after(form);
  title.focus();
}

/**
 * The selected task in the shared detail panel (D-036), opened on its Task tab. The Pipeline and System diff tabs are
 * always there (D-123); the card comes from the list already loaded, the steps from one small read.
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
  let pool = null;
  let jobs = [];
  let autoMerge = null; // ADR 0235: the auto-merge decision of the task's pull request
  let ratings = null; // ADR 0246: the reviewer's win and shipping-risk ratings
  let secondOpinionNotRun = null; // ADR 0247: a required second opinion that did not run, with its reason
  // The task's background jobs and the pool state, read again on every reload so the banner never goes stale.
  const refresh = async () => {
    const [runs, status] = await Promise.all([get(`${base(key)}/runs`).catch(() => null), get(`${base(key)}/pool/status`).catch(() => null)]);
    if (runs && Array.isArray(runs.jobs)) jobs = runs.jobs;
    if (status) pool = poolStateOf(status);
  };
  // The second paint takes the list that `changed` just read, so a new run clears the empty tab marks.
  const reload = async () => { await refresh(); paint(); await changed?.(); paint(); };
  const paint = () => {
    if (String(sel.id) !== id) return;
    const listed = ((sel.data && sel.data.items) || []).find(i => String(i.id) === id);
    if (listed) { item = listed; card = (sel.data.cards && sel.data.cards[id]) || card; }
    const running = runningOf(sel.data, jobs).get(id) || null;
    // The question card sits under the next-step bar on every tab, so it is read for any tab.
    if (!question && needsAnswer(item, card)) {
      question = { element: null };
      questionBlock(key, item, reload).then(q => { question = q; paint(); }).catch(e => toast(e.message, true));
    }
    clear(view).append(detailPanel(key, item, card, state, paint, jobs, reload, steps, question && question.element, { from: 'tasks', pool, running, autoMerge, ratings, secondOpinionNotRun, place: queuePlace(sel.data && sel.data.items, id), taskTab: taskBody, hash: null, open: sel.open, onClose: () => sel.close(), tracker: !!sel.data && sel.data.localTasks === false }));
  };
  paint();
  // The panel is already drawn from the list item; a failed refresh keeps that first view.
  refresh().then(paint).catch(() => {});
  // The card only adds optional ratings and auto-merge facts; without them the panel is complete.
  get(`${base(key)}/tasks/${encodeURIComponent(id)}/card`).then(one => { if (one && (one.autoMerge || one.ratings || one.secondOpinionNotRun)) { autoMerge = one.autoMerge || null; ratings = one.ratings || null; secondOpinionNotRun = one.secondOpinionNotRun || null; paint(); } }).catch(() => {});
  await renderTaskTab({ ...ctx, view: taskBody }, id, changed, { tree: sel.tree, open: sel.open, items: sel.data && sel.data.items });
  const readSteps = async () => { try { steps = await get(`${base(key)}/tasks/${encodeURIComponent(id)}/steps`); } catch { steps = null; } };
  // Repaint only when the steps show: on another tab, or when they fill the empty Pipeline tab. The Task tab keeps its form.
  const paintSteps = () => {
    if (steps && ((state.tab && state.tab !== 'task') || hasPipeline(item, card, steps, jobs) !== hasPipeline(item, card, null, jobs))) paint();
  };
  await readSteps();
  paintSteps();
  // The steps answer never waits for the tracker, so ask again while the pull request status is still being read.
  const checking = () => ((steps && steps.stages) || []).some(s => (s.subSteps || []).some(c => c.note === 'checking…'));
  void (async () => {
    for (let n = 0; n < 40 && String(sel.id) === id && checking(); n++) {
      await new Promise(done => setTimeout(done, 3000));
      await readSteps();
      if (!checking()) paintSteps();
    }
  })();
}

/** The triage notes under the facts: the reason (the question for a person) with the risk. Running or failed is the bar's sentence. */
export function triageNotes(detail) {
  const tr = detail.triage;
  if (!tr || !tr.reason) return null;
  return h('div', { class: 'stack task-notes' }, h('div', { class: 'task-triage', 'data-part': 'task-triage' },
    h('h5', {}, tr.label === 'agent-ready' ? 'Triage' : 'Triage: a person decides', h('span', { class: 'task-when' }, ` · ${tr.risk} risk · ${ago(tr.triagedAt)}`)),
    h('div', { class: 'md desc-md', 'data-part': 'triage-reason' }, renderMarkdownNodes(tr.reason)),
    detailedDescription(tr.detailedDescription)));
}

/** A task number as a link that opens it here (Tasks page) or by address (Pipeline page), with its title when known. */
function taskRef(key, id, titles, open) {
  const title = titles && titles.get(String(id));
  return h('span', { class: 'task-ref' },
    h('a', { href: `#/p/${encodeURIComponent(key)}/tasks/${encodeURIComponent(id)}`, onclick: open ? ev => { ev.preventDefault(); open(String(id)); } : null }, `#${id}`),
    title ? ` ${title}` : null);
}

/** Titles of every task in the tree, for Parent and Depends on. */
function treeTitles(tree, out = new Map()) {
  for (const n of tree || []) { out.set(String(n.id), n.title); treeTitles(n.children, out); }
  return out;
}

/**
 * The inline edit form of the Task tab: title, description and labels, Save changes and Cancel. It opens from Edit
 * (data-action="edit-task"). The Task tab only calls it, so the form can change without the tab.
 */
export function editTaskForm({ key, task, onSaved, onCancel }) {
  const title = h('input', { type: 'text', value: task.title, maxlength: 300 });
  const parsed = parseAcceptance(task.body);
  const body = h('textarea', { rows: 10 }); body.value = parsed.story;
  const at = acceptanceField(parsed.items);
  const labels = h('input', { type: 'text', value: task.labels.join(', ') });
  const images = imageInput(body, { key });
  const save = h('button', { class: 'bt p', type: 'submit', 'data-action': 'save-task', hidden: true }, 'Save changes');
  const form = h('form', { class: 'stack task-edit', 'data-part': 'task-edit-form' },
    field('Title', title), field('Description', body), images, at.label, field('Labels', labels, 'Comma separated. depends-on:N makes the task wait for task N.'),
    h('div', { class: 'row' }, save, h('button', { type: 'button', class: 'bt', onclick: onCancel }, 'Cancel')));
  // Save changes shows, blue, only once a field differs from the task.
  const now = () => JSON.stringify([title.value, body.value, at.input.value, labels.value]);
  const was = now();
  const dirty = () => { save.hidden = now() === was; };
  form.addEventListener('input', dirty);
  form.addEventListener('change', dirty);
  form.addEventListener('submit', async ev => {
    ev.preventDefault();
    if (now() === was) return;
    await images.settled();
    try {
      await put(`${base(key)}/tasks/${task.number}`, { title: title.value, body: composeBody(body.value, at.input.value), labels: labels.value.split(',').map(s => s.trim()).filter(Boolean) });
      toast('Saved. Triage is now stale: triage again.');
      await onSaved();
    } catch (e) { toast(e.message, true); }
  });
  return form;
}

/**
 * The Task tab of the shared panel: Edit (the run actions are on the panel's next-step bar), the
 * facts (state and triage, labels, parent, depends on, created and updated), the triage notes, the description, the
 * comments and the history. Used by the Tasks page and, through the same panel, the Pipeline page.
 * opts: inPanel (the panel shows number and title), titles (Map id -> title), open(id) to open a linked task here.
 */
export async function renderDetail(ctx, id, changed, { inPanel = false, titles = null, open = null } = {}) {
  const { view, key } = ctx;
  const holder = h('div', { class: 'task-tab' });
  view.append(holder);
  const slots = detailSlots(view); // the head line's group and update time, and the Details window's facts
  const number = Number(id);
  let editing = false;
  const openedParts = new Set(); // the folded rows a person opened: kept while load() draws the tab again

  // Edit from the next-step bar ("Change the task text instead", "Edit" in the head) opens the form here.
  holder.openEdit = () => { takeEditRequest(id); editing = true; load(); };
  // The page asks the tab to read the task again when it changed (a triage ended). Not while the form is open or a
  // comment is being written: then it answers false and the page asks again on its next refresh.
  holder.refresh = () => {
    const writing = holder.querySelector && holder.querySelector('.task-comment-form textarea');
    if (editing || (writing && writing.value && writing.value.trim())) return false;
    // A quiet reload that fails keeps the form and the text already shown; nothing to tell the person.
    load({ quiet: true }).catch(() => {});
    return true;
  };
  async function load({ quiet = false } = {}) {
    if (takeEditRequest(id)) editing = true;
    let detail;
    try { detail = await get(`${base(key)}/tasks/${number}`); }
    catch (e) {
      clear(holder);
      if (TRACKER_NOTE.test(e.message)) {
        // Tracker task: the workspace has no copy of it. This is information, not an error.
        holder.append(h('div', { class: 'card stack', 'data-part': 'tracker-empty' },
          h('p', { class: 'task-note muted', role: 'note' }, e.message),
          emptyState(`Task #${number} is not imported from the tracker yet, so its text and history are not shown here. Open it in the tracker to read or edit it, import the work items in Settings to read it here, or triage it or add it to the pool from the task list.`, null, 'No detail here'),
          e.url ? h('a', { class: 'bt p', href: e.url, target: '_blank', rel: 'noopener noreferrer', 'data-part': 'tracker-open' }, 'Open in the tracker ↗') : null));
      } else holder.append(h('div', { class: 'banner bad' }, e.message));
      return;
    }
    const t = detail.task;
    // The imported copy of a tracker's work item is read only; its actions go by the tracker id (detail.workItemId).
    const wid = detail.workItemId ?? t.id;
    const locked = !!detail.readOnly;
    const tr = detail.triage;
    const pill = triagePill({ triage: tr });
    const deps = dependsOn(t.labels);
    const shownLabels = plainLabels(t.labels);
    const comment = h('textarea', { rows: 3, placeholder: 'Write a comment', 'aria-label': 'Comment' });
    // Add comment is outlined and only enabled once there is text.
    const addComment = h('button', { type: 'button', class: 'bt', 'data-action': 'add-comment', disabled: true, onclick: async ev => {
      if (!comment.value.trim()) return;
      await busy(ev.currentTarget, async () => { try { await post(`${base(key)}/tasks/${t.number}/comments`, { text: comment.value }); await load(); } catch (e) { toast(e.message, true); } });
    } }, 'Add comment');
    comment.addEventListener('input', () => { addComment.disabled = !comment.value.trim(); });
    const fact = (label, ...value) => [h('dt', {}, label), h('dd', {}, ...value)];
    const { story, items: atItems } = parseAcceptance(t.body);
    const criteria = (tr && tr.acceptanceCriteria) || [];
    const parts = descriptionParts(story, {
      render: story => descriptionNodes(story, key, t.number), opened: openedParts,
      criteria: { node: criteriaList(criteria), count: criteria.length } });
    clear(holder);
    // The head line of the panel shows the group and the update time; the facts are in the Details window.
    clear(slots.group);
    if (t.parentNumber) append(slots.group, ['group ', taskRef(key, t.parentNumber, titles, open)]);
    slots.group.hidden = !t.parentNumber;
    slots.updated.textContent = t.updatedAt ? `updated ${dayTime(t.updatedAt)}` : '';
    slots.updated.hidden = !t.updatedAt;
    clear(slots.body);
    append(slots.body, [
      h('dl', { class: 'tfacts', 'data-part': 'task-facts' },
        fact('State', t.state, ' · ', h('span', { class: `tt-tri ${pill.cls}` }, h('i', { 'aria-hidden': 'true' }), pill.text)),
        fact('Labels', shownLabels.length ? h('span', { class: 'tt-labels' }, shownLabels.map(l => h('span', { class: `tt-label ${labelClass(l)}` }, l))) : h('span', { class: 'muted' }, 'none')),
        fact('Parent', t.parentNumber ? taskRef(key, t.parentNumber, titles, open) : h('span', { class: 'muted' }, 'none')),
        fact('Depends on', deps.length ? deps.map((d, i) => [i ? ', ' : null, taskRef(key, d, titles, open)]) : h('span', { class: 'muted' }, 'nothing')),
        githubIssue(t) ? fact('Source', h('a', { class: 'chip', 'data-part': 'task-github', href: githubIssue(t).url, target: '_blank', rel: 'noopener noreferrer' }, githubIssue(t).text + ' ↗')) : null,
        fact('Created', `${t.author} · ${dayTime(t.createdAt)}`, t.updatedAt && t.updatedAt !== t.createdAt ? ` · updated ${dayTime(t.updatedAt)}` : null)),
      triageNotes(detail),
      locked ? null : modelPanel({ url: `${base(key)}/tasks/${t.number}/models`, level: 'task', settingsHref: `#/p/${encodeURIComponent(key)}/settings` }),
      h('details', { class: 'task-history', 'data-part': 'task-history' },
        h('summary', { class: 'task-sec' }, `History · ${detail.history.length}`),
        detail.history.length ? h('ul', { class: 'task-history-list' }, detail.history.map(e => h('li', {}, `${e.summary} `, h('span', { class: 'when' }, dayTime(e.createdAt)), e.detail ? h('div', { class: 'muted small prewrap' }, e.detail) : null))) : h('p', { class: 'muted' }, 'Nothing yet.'))]);
    clear(holder);
    append(holder, [
      inPanel ? null : h('h1', {}, `#${wid} ${t.title}`),
      editing && !locked
        ? editTaskForm({ key, task: t, onSaved: async () => { editing = false; await load(); }, onCancel: () => { editing = false; load(); } })
        : !story.trim() ? h('p', { class: 'muted task-nobody' }, 'No description.')
          : parts.open.length ? h('div', { class: 'task-body', 'data-part': 'task-body' }, parts.open) : null, // every part may be folded
      editing && !locked ? null : acceptanceBlock(atItems, criteria, { compact: true, criteriaFolded: !!parts.fold, states: statesOf(atItems, detail.acceptanceResults), run: detail.acceptanceRun, when: dayTime, ...(locked ? {} : { onEdit: () => { editing = true; load(); } }) }),
      editing && !locked ? null : parts.fold,
      commentsSection(detail.comments, locked ? null : h('div', { class: 'stack task-comment-form' }, comment, h('div', {}, addComment)), { you: t.author, when: dayTime })]);
    // Only a change made here (save, close, comment, triage) refreshes the list; the first paint must not.
    if (changed && !first && !quiet) changed();
  }
  let first = true;
  await load();
  first = false;
}
