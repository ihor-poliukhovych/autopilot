import { get, del, post, put } from './api.js';
import { h, clear, toast, emptyState, ask, svgIcon, badge } from './dom.js';
import { btn } from './buttons.js';
import { expandedStore } from './tree.js';
import { changedThisWeek, flattenEntries, groupByKind, renderKbTree, staleSince, isoDay, KIND_ORDER, kindLabel } from './knowledge-tree.js';
import { savedText, pendingNote, pendingPaths, pendingLabel } from './kb-updates.js';
import { renderProposals } from './knowledge-proposals.js';
import { renderEntry } from './knowledge-reader.js';
import { renderEditor, isEditable, toBody } from './knowledge-editor.js';
import { createSearch } from './knowledge-search.js';
import { analysisAction } from './knowledge-analysis.js';
import { renderAsk, askIcon, createAskMemory } from './knowledge-ask.js';
import { createDecisionPanel } from './decisions-panel.js';
import { fileOfPath, recordPath, statusText, statusTone, STATUS_FILTERS } from './decisions-model.js';
import { renderSkill, SKILL_ROUTE } from './knowledge-skill.js';

export { diffLines } from './knowledge-proposals.js';

const api = key => `/projects/${encodeURIComponent(key)}/kb`;
const PENCIL = 'M11 2.5 13.5 5 6 12.5H3.5V10z';

/** Address of an entry on the Knowledge page; the whole path is one encoded part. */
export const entryHref = (key, path) => `#/p/${encodeURIComponent(key)}/knowledge/${encodeURIComponent(path)}`;

/** The marker pathFromRest returns for the Ask pane (#/p/key/knowledge/ask). It is no entry path: entries live under a folder. */
export const ASK_ROUTE = 'ask';

/** The marker pathFromRest returns for the open Decisions group (#/p/key/knowledge/decisions; the old Decisions tab redirects here). */
export const DECISIONS_ROUTE = 'decisions';

/** The entry path in the route (#/p/key/knowledge/<path>), null for the proposals view, or the marker of the Ask pane, the project skill or the Decisions group. */
export function pathFromRest(rest) {
  const path = (rest || []).join('/');
  if (path === ASK_ROUTE || path === SKILL_ROUTE || path === DECISIONS_ROUTE) return path;
  return !path || path === 'proposals' ? null : path;
}

/**
 * The Knowledge page (D-092): a bar with the counts and the page actions, then a 340px left column (search, the
 * "Proposals to review" row, the entries grouped by kind) and the right pane. The right pane reads the selected entry;
 * without one it is the review queue of the proposals that wait for a person, the one job here that waits on someone.
 */
export async function render(ctx) {
  const { view, key } = ctx;
  const left = h('div', { class: 'app-left', 'data-part': 'kb-left', role: 'region', 'aria-label': 'Knowledge entries' });
  // On a phone (max-width 640px) the page is two screens: the list first, the entry after a pick.
  // Back is only shown there; it returns to the list and keeps the open entry and any unsaved edits.
  const back = h('button', { type: 'button', class: 'bt g kb-back', 'data-part': 'kb-back', 'aria-label': 'Back to the list', onclick: () => showList() }, '‹ Back');
  const pane = h('div', { 'data-part': 'kb-pane' });
  const right = h('div', { class: 'app-right', 'data-part': 'kb-right', role: 'region', 'aria-label': 'Entry' }, back, pane);
  // Says which entry is open, for screen readers.
  const announce = h('p', { class: 'sr-only', role: 'status', 'aria-live': 'polite', 'data-part': 'kb-announce' });
  const layout = h('div', { class: 'app-layout kb-layout', 'data-page': 'knowledge', 'data-screen': 'list' }, left, right, announce);
  const top = h('div', { class: 'kb-top', 'data-part': 'kb-top' });
  view.append(top, layout);
  const setScreen = screen => layout.setAttribute('data-screen', screen);
  const phone = () => globalThis.matchMedia?.('(max-width: 640px)').matches === true;

  // mode: 'read' (reader or proposals), 'edit' (the selected entry), 'new' (a new entry), 'ask' (the Ask pane) or 'skill' (the project skill).
  const fromRoute = pathFromRest(ctx.rest);
  const routeMode = fromRoute === ASK_ROUTE ? 'ask' : fromRoute === SKILL_ROUTE ? 'skill' : 'read';
  const marker = routeMode !== 'read' || fromRoute === DECISIONS_ROUTE;
  const page = { key, selected: marker ? null : fromRoute, entries: [], groups: [], mode: routeMode, dirty: false, preset: null, status: '' };
  if (page.selected || page.mode !== 'read') setScreen('entry');
  // The last question and answer live here, in the page's memory, and nowhere else: a reload or leaving the page clears them.
  const askMemory = createAskMemory();
  let askPane = null;

  function showList() {
    setScreen('list');
    // The tree is hidden while the search box has text; then the opened entry is its hit, or else the search box.
    const inScope = treeBox.hidden ? search.results.querySelectorAll('.kb-hit') : treeBox.querySelectorAll('.tree-row');
    const row = page.selected && [...inScope].find(r => r.dataset.path === page.selected);
    (row || search.input).focus?.();
  }
  function showEntry() {
    setScreen('entry');
    if (phone()) back.focus?.();
  }
  const expanded = expandedStore(`autopilot.kb.closed.${key}`);
  // The old Decisions address opens the Decisions group, whatever the person folded before.
  if (fromRoute === DECISIONS_ROUTE || fileOfPath(page.selected)) expanded.set('adr', true);
  const treeBox = h('div', { 'data-part': 'kb-tree' });

  // The bar: counts on the left (entries, proposals that wait, changes pending in the pull request), actions on the right.
  const count = h('span', { 'data-part': 'kb-count' });
  const waiting = h('span', { class: 'hot', 'data-part': 'kb-waiting' });
  waiting.hidden = true;
  const pendingList = h('div', { class: 'kb-pending-list', id: 'kb-pending-list', 'data-part': 'kb-pending-box' });
  pendingList.hidden = true;
  // The list: the files, then a row that asks the pull request host again (reads never do). The row is built once, so
  // the button keeps the focus while the files above it are redrawn. aria-disabled, not disabled, for the same reason.
  const pendingFiles = h('div', {});
  const checkBtn = btn({ label: 'Check the pull request again', attrs: { 'data-part': 'kb-pending-refresh' }, onclick: () => checkPending() });
  const checkedLine = h('span', { class: 'kb-pending-checked', 'data-part': 'kb-pending-checked', style: 'font-size: var(--fs-sm); color: var(--muted)' });
  pendingList.append(pendingFiles, h('div', { class: 'kb-pending-act', style: 'display: flex; flex-wrap: wrap; align-items: center; gap: var(--sp-8); margin-top: var(--sp-8)' }, checkBtn, checkedLine));
  let checking = false;
  const pendingBtn = h('button', { type: 'button', class: 'kb-pending-btn', 'data-part': 'kb-pending-btn', 'aria-expanded': 'false', 'aria-controls': 'kb-pending-list',
    onclick: () => { pendingList.hidden = !pendingList.hidden; pendingBtn.setAttribute('aria-expanded', String(!pendingList.hidden)); } });
  pendingBtn.hidden = true;
  const analysis = analysisAction({ key, onProposals: () => select(null, { open: true }) });
  // #859: creating is a real second choice, not the next step: "+ New entry" outlined, "Add skill" quiet.
  const skillBtn = btn({ label: 'Add skill', kind: 'text', attrs: { 'data-part': 'kb-add-skill' }, onclick: () => startNew({ kind: 'skill', folder: 'skills' }) });
  const newBtn = btn({ label: 'New entry', icon: 'plus', attrs: { 'data-part': 'kb-new' }, onclick: () => startNew() });
  top.append(
    h('div', { class: 'bar kb-bar' },
      h('div', { class: 'stats' }, count, waiting, pendingBtn),
      h('div', { class: 'kb-actions' }, analysis.button, skillBtn, newBtn)),
    analysis.status, pendingList);

  // The left column: search, the proposals row (this page's inbox), then the list; search results replace the list.
  const proposalsCount = h('span', { class: 'kb-nav-count', 'data-part': 'kb-proposals-count' });
  const proposalsBtn = h('button', { type: 'button', class: 'kb-nav', 'data-part': 'kb-proposals-btn', onclick: () => select(null, { open: true }) },
    h('span', { class: 'kb-nav-label' }, 'Proposals to review'), proposalsCount);
  // The Ask row sits right under the proposals row, hides with it while the search box has text.
  const askBtn = h('button', { type: 'button', class: 'kb-nav', 'data-part': 'kb-ask-btn', 'aria-pressed': 'false', onclick: () => openAsk() },
    askIcon(), h('span', { class: 'kb-nav-label' }, 'Ask a question'));
  // The project skill comes first: the one text every agent of the project gets.
  const skillState = h('span', { class: 'muted small', 'data-part': 'kb-skill-state' });
  const projectSkillBtn = h('button', { type: 'button', class: 'kb-nav', 'data-part': 'kb-skill-btn', 'aria-pressed': 'false', onclick: () => openSkill() },
    h('span', { class: 'kb-nav-label' }, 'Project skill'), skillState);
  const search = createSearch({ key, onOpen: path => select(path), onActive: on => { treeBox.hidden = on; projectSkillBtn.hidden = on; proposalsBtn.hidden = on; askBtn.hidden = on; } });
  left.append(h('section', { class: 'card kb-tree-card' }, search.box, search.results, projectSkillBtn, proposalsBtn, askBtn, treeBox));

  // The number of proposals that wait: the bar, the proposals row.
  function showWaiting(n) {
    proposalsCount.textContent = n ? String(n) : '';
    proposalsCount.hidden = !n;
    waiting.hidden = !n;
    clear(waiting);
    if (n) waiting.append(h('b', {}, String(n)), ` ${n === 1 ? 'proposal waits' : 'proposals wait'} for you`);
  }

  // Path -> staleSince result for the entries under docs/knowledge that were not reviewed for a long time.
  function staleEntries() {
    const today = new Date();
    const out = new Map();
    for (const e of page.entries) {
      const s = isEditable(e.path) ? staleSince(e, today) : null;
      if (s) out.set(e.path, s);
    }
    return out;
  }

  // The line next to the check button: when git was read, or that the host was just asked.
  function checkedText() {
    if (page.checked) return 'Checked just now';
    const at = page.viewAt ? new Date(page.viewAt) : null;
    if (!at || Number.isNaN(at.getTime())) return '';
    const two = n => String(n).padStart(2, '0');
    const read = `Read from git at ${two(at.getHours())}:${two(at.getMinutes())}.`;
    return phone() ? read : `${read} Merged or closed pull requests show after a save or a check.`;
  }

  // Until the first tree answer: a line in the bar and skeleton rows in place of the list.
  function paintLoading() {
    count.className = 'muted';
    count.textContent = 'Loading the knowledge base…';
    showWaiting(0);
    treeBox.setAttribute('aria-busy', 'true');
    clear(treeBox).append(...[1, 2, 3].map(() => h('div', { class: 'skeleton' })));
  }

  function paintTree() {
    if (page.loading) return;
    count.className = '';
    treeBox.removeAttribute('aria-busy');
    clear(count).append(h('b', {}, String(page.entries.length)), ` ${page.entries.length === 1 ? 'entry' : 'entries'}`);
    const files = page.pending?.files?.length || 0;
    pendingBtn.hidden = !files;
    pendingBtn.textContent = files ? `${files} ${files === 1 ? 'change' : 'changes'} ${pendingLabel(page.pending).replace(/^Pending/, 'pending')} ▾` : '';
    // On a phone the toggle keeps a touch-sized hit area and the check button fills the list.
    pendingBtn.style.cssText = files && phone() ? 'display: inline-flex; align-items: center; min-height: var(--h-touch)' : '';
    checkBtn.style.cssText = phone() ? 'flex: 1 1 100%' : '';
    checkedLine.textContent = checkedText();
    clear(pendingFiles);
    const note = pendingNote(page.pending);
    if (note) pendingFiles.append(note);
    else {
      pendingList.hidden = true;
      pendingBtn.setAttribute('aria-expanded', 'false');
    }
    const system = page.groups.some(g => g.kind === 'system');
    proposalsBtn.setAttribute('aria-pressed', String(page.selected === null && page.mode === 'read'));
    projectSkillBtn.setAttribute('aria-pressed', String(page.mode === 'skill'));
    skillState.textContent = page.skill && !page.skill.exists ? 'not written' : '';
    askBtn.setAttribute('aria-pressed', String(page.mode === 'ask'));
    if (!page.entries.length && !system && !page.folder) {
      clear(treeBox);
      treeBox.append(emptyState('Add Markdown files under docs/knowledge in the project and they show up here, grouped by kind.', null, 'No entries yet'));
      return;
    }
    const decisionGroup = page.groups.some(g => g.kind === 'adr');
    renderKbTree(treeBox, {
      groups: displayGroups(), selected: page.selected, expanded, onSelect: path => select(path), pendingPaths: pendingPaths(page.pending), pendingLabel: pendingLabel(page.pending), stale: staleEntries(),
      groupActions: decisionGroup ? { adr: newDecisionBtn } : {},
      groupExtras: { ...(decisionGroup ? { adr: statusRow() } : {}), ...(page.workspace ? { workspace: workspaceInfo(page.workspace) } : {}), ...(page.folder ? { folder: folderInfo(page.folder) } : {}) },
      rowBadge: path => {
        const r = decisionOf(path);
        return r ? badge(statusText(r), statusTone(r.statusKind)) : null;
      },
    });
  }

  // ----- the Workspace group (task 923): what the home folder is, where it is and its content hash -----
  function workspaceInfo(ws) {
    return h('div', { class: 'kb-ws-info', 'data-part': 'kb-ws-info' },
      h('p', { class: 'muted small' }, 'Shared by every project unless it sets "home": false. Agents only read it.'),
      h('p', { class: 'small' }, h('span', { class: 'muted' }, 'Folder '), h('code', { 'data-part': 'kb-ws-folder' }, ws.folder)),
      ws.hash ? h('p', { class: 'small' }, h('span', { class: 'muted' }, 'Content hash '), h('code', { 'data-part': 'kb-ws-hash' }, ws.hash)) : null,
      ws.warning ? h('p', { class: 'small kb-ws-warn', role: 'alert', 'data-part': 'kb-ws-warning' }, ws.warning) : null);
  }

  // ----- the Knowledge folder group (task 1197): the folder a person set in Settings; agents only read it -----
  function folderInfo(f) {
    return h('div', { class: 'kb-ws-info', 'data-part': 'kb-folder-info' },
      h('p', { class: 'muted small' }, 'Your folder, set in Settings › Context and skills. Agents only read it; empty files are not given to them.'),
      h('p', { class: 'small' }, h('span', { class: 'muted' }, 'Folder '), h('code', { 'data-part': 'kb-folder-path' }, f.path)),
      f.hash ? h('p', { class: 'small' }, h('span', { class: 'muted' }, 'Content hash '), h('code', { 'data-part': 'kb-folder-hash' }, f.hash)) : null,
      f.warning ? h('p', { class: 'small kb-ws-warn', role: 'alert', 'data-part': 'kb-folder-warning' }, folderWarning(f)) : null);
  }
  // The warning of the server, with what to do next when the folder is not there.
  const folderWarning = f => (f.exists ? f.warning : `${f.warning} Runs go on without it. Plug in the drive or change the path in Settings › Context and skills.`);
  const filesOf = nodes => nodes.flatMap(n => (n.type === 'folder' ? filesOf(n.children || []) : [n]));

  // ----- the Decisions group (task 832): the same records the old Decisions tab listed, with its actions -----
  const decisionOf = path => { const f = fileOfPath(path); return f ? decisions.state.items.find(r => r.file === f) ?? null : null; };
  // The tree groups, with the status chip of the Decisions group applied to its rows.
  function displayGroups() {
    if (!page.status) return page.groups;
    return page.groups.map(g => g.kind !== 'adr' ? g : { ...g, entries: g.entries.filter(e => decisionOf(e.path)?.statusKind === page.status) });
  }
  const newDecisionBtn = btn({ label: 'New decision', icon: 'plus', attrs: { 'data-part': 'dec-new' }, onclick: () => startNewDecision() });
  // The chip row under the Decisions row: shown only while the group is open (the tree draws it then).
  function statusRow() {
    return h('div', { class: 'dec-chips', role: 'group', 'aria-label': 'Filter decisions by status', 'data-part': 'dec-status' },
      STATUS_FILTERS.map(([value, label]) => h('button', {
        type: 'button', class: 'dec-chip' + (page.status === value ? ' on' : ''), 'data-part': 'dec-chip', 'data-status': value, 'aria-pressed': String(page.status === value),
        onclick: () => { page.status = value; paintTree(); },
      }, value ? label : 'All')));
  }
  const decisions = createDecisionPanel({
    key, pane, announce,
    onOpen: file => select(recordPath(file)),
    onEdit: () => { page.mode = 'edit'; paintRight(); },
    onRead: () => { page.mode = 'read'; page.dirty = false; paintRight(); },
    onDirty: dirty => { page.dirty = dirty; },
    onChanged: async (file, { edit }) => { await loadTree(); await select(recordPath(file), { force: true, mode: edit ? 'edit' : 'read' }); },
    onDeleted: async () => { await loadTree(); await select(null, { force: true }); },
    onCancelNew: () => select(page.selected, { force: true }),
    mayLeave: () => mayLeave(),
  });

  async function startNewDecision() {
    if (!await mayLeave()) return;
    page.mode = 'new-decision';
    expanded.set('adr', true);
    paintTree();
    await paintRight();
    showEntry();
  }

  // The Decisions group is always there once the project has entries, so "New decision" has a place before the first record.
  function withDecisions(groups) {
    if (!page.entries.length || groups.some(g => g.kind === 'adr')) return groups;
    const at = groups.findIndex(g => KIND_ORDER.indexOf(g.kind) > KIND_ORDER.indexOf('adr') || KIND_ORDER.indexOf(g.kind) < 0);
    const empty = { kind: 'adr', label: kindLabel('adr'), entries: [] };
    return at < 0 ? [...groups, empty] : [...groups.slice(0, at), empty, ...groups.slice(at)];
  }

  // One tree answer: the entries, what is pending and how many proposals wait (the proposals view also reports the
  // number after each decision).
  function applyTree(tree) {
    page.entries = flattenEntries(tree.roots);
    page.pending = tree.pending || null;
    page.saveLabel = tree.storage?.saveLabel || null;
    page.viewAt = tree.viewAt || null;
    page.skill = tree.projectSkill || null;
    page.checked = false;
    // The System group comes first: generated pages, read only, never counted as entries.
    const system = (tree.system || []).map(e => ({ path: e.path, title: e.title, kind: 'system', tags: e.tags || [] }));
    // The Workspace group sits next to it: the entries of the home folder, which are edited in place.
    page.workspace = tree.workspace || null;
    const workspace = (page.workspace?.entries || []).map(e => ({ path: e.path, title: e.title, kind: e.kind || 'note', tags: e.tags || [] }));
    // The Knowledge folder group follows Workspace: drawn whenever the server sends it (even with no files or a warning), never without the setting.
    page.folder = tree.folder || null;
    const folderFiles = page.folder ? filesOf(page.folder.nodes || []).map(n => ({ path: n.path, title: n.empty ? n.name : (n.title || n.name), kind: 'folder' })) : [];
    const recent = changedThisWeek(page.entries, new Date());
    page.groups = [
      ...(recent.length ? [{ kind: 'recent', label: 'Changed this week', entries: recent }] : []),
      ...(system.length ? [{ kind: 'system', label: 'System', entries: system }] : []),
      ...(page.workspace && (workspace.length || page.workspace.warning) ? [{ kind: 'workspace', label: 'Workspace', entries: workspace }] : []),
      ...(page.folder ? [{ kind: 'folder', label: 'Knowledge folder', entries: folderFiles, nodes: page.folder.nodes || [], count: page.folder.count ?? folderFiles.length }] : []),
      ...withDecisions(groupByKind(page.entries)),
    ];
    if (typeof tree.proposals === 'number') showWaiting(tree.proposals);
  }

  async function loadTree() {
    try {
      applyTree(await get(`${api(key)}/tree`));
    } catch (e) {
      page.entries = []; page.groups = []; page.pending = null;
      toast(e.message, true);
    }
    await decisions.load();
    page.loading = false;
    paintTree();
  }

  // "Check the pull request again": the one read that asks the pull request host.
  async function checkPending() {
    if (checking) return;
    checking = true;
    const number = page.pending?.number;
    checkBtn.setAttribute('aria-disabled', 'true');
    checkBtn.setAttribute('aria-busy', 'true');
    clear(checkBtn).append(h('span', { class: 'spinner', 'aria-hidden': 'true' }), 'Checking the pull request…');
    try {
      applyTree(await get(`${api(key)}/tree?refresh=true`));
      page.checked = true;
      paintTree();
      if (!page.pending) {
        // The open entry loses its "A change waits" bar too; an editor is left alone.
        if (page.mode === 'read' && page.selected) await paintRight();
        announce.textContent = `${number ? `PR #${number}` : 'The pull request'} is merged or closed; nothing is pending`;
        proposalsBtn.focus();
      }
    } catch (e) {
      toast(e.message, true);
    } finally {
      checking = false;
      checkBtn.removeAttribute('aria-disabled');
      checkBtn.removeAttribute('aria-busy');
      checkBtn.textContent = 'Check the pull request again';
    }
  }

  // Only the newest pick may draw the right pane: a slow answer for an older pick is dropped.
  let drawn = 0;
  async function paintRight() {
    const mine = ++drawn;
    askPane?.destroy();
    askPane = null;
    if (page.mode === 'ask') {
      askPane = renderAsk({ view: pane, key, memory: askMemory, onOpen: path => select(path), onNewEntry: () => startNew() });
      announce.textContent = 'Ask the knowledge base';
      return;
    }
    if (page.mode === 'skill') {
      await renderSkill({ view: pane, key, onDirty: dirty => { page.dirty = dirty; }, onSaved: loadTree, announce: text => { announce.textContent = text; } });
      return;
    }
    if (page.mode === 'new') {
      clear(pane).append(editor(null));
      announce.textContent = 'New entry';
      return;
    }
    if (page.mode === 'new-decision') { decisions.showNew(); return; }
    const record = fileOfPath(page.selected);
    if (record) {
      await decisions.show(record, { edit: page.mode === 'edit', current: () => mine === drawn });
      return;
    }
    if (!page.selected) {
      clear(pane);
      announce.textContent = 'Knowledge proposals';
      const titles = new Map(page.entries.map(e => [e.path, e.title]));
      await renderProposals({ view: pane, key, titles, changed: loadTree, onCount: n => { if (n !== null) showWaiting(n); }, onDirty: dirty => { page.dirty = dirty; } });
      return;
    }
    let entry;
    try {
      entry = await get(`${api(key)}/entry?path=${encodeURIComponent(page.selected)}`);
    } catch (e) {
      if (mine !== drawn) return;
      clear(pane).append(h('div', { class: 'card kb-pane' }, emptyState(e.message, null, 'Cannot open this entry'),
        h('p', { class: 'kb-pane-act' }, btn({ label: 'Show the proposals', onclick: () => select(null, { open: true }) }))));
      announce.textContent = 'Cannot open this entry';
      return;
    }
    if (mine !== drawn) return;
    if (page.mode === 'edit' && !entry.generated && isEditable(entry.path)) {
      clear(pane).append(editor(entry));
      announce.textContent = `Editing ${entry.title || entry.path}`;
      return;
    }
    page.mode = 'read';
    const known = new Set(page.entries.map(x => x.path));
    // Edit is a pencil next to the title (D-087 rule 4); Delete is the red outline button and always asks.
    const editable = isEditable(entry.path);
    // An entry of the person's knowledge folder is only read: the pencil stays, disabled, and says why.
    const fromFolder = !!entry.folder;
    const edit = entry.generated ? null : h('button', {
      type: 'button', class: 'bt i', 'data-part': 'kb-edit', disabled: !editable,
      title: fromFolder ? 'Autopilot only reads this folder. Edit the file in your own editor, then reload the page.' : editable ? 'Edit this entry' : 'Files outside docs/knowledge are read only here',
      'aria-label': fromFolder ? 'Edit (not available)' : 'Edit this entry',
      onclick: () => { page.mode = 'edit'; paintRight(); },
    }, svgIcon(PENCIL, 14, 16));
    // Only entries under docs/knowledge can be deleted here; decision records have their own reader (decisions-panel.js).
    const remove = !entry.generated && editable
      ? btn({ label: 'Delete', kind: 'danger', attrs: { 'data-part': 'kb-delete' }, onclick: ev => removeEntry(entry, ev.currentTarget) })
      : null;
    const pending = pendingPaths(page.pending).has(entry.path) ? { label: pendingLabel(page.pending), url: page.pending?.url || null } : null;
    // Only entries this page can save get the not-reviewed bar.
    const stale = !entry.generated && !entry.home && editable ? staleSince(entry) : null;
    clear(pane).append(renderEntry({ entry, key, known, pending, stale, onMarkReviewed: () => markReviewed(entry), onOpen: path => select(path), actions: [edit, remove].filter(Boolean) }));
    announce.textContent = `Opened ${entry.title || entry.path}`;
  }

  // Saves the entry as it is with `reviewed` set to today, through the same PUT as the editor. True when it worked.
  async function markReviewed(entry) {
    const values = {
      path: entry.path, title: entry.title || '', kind: entry.kind, tags: (entry.tags || []).join(', '), status: entry.status || '',
      updated: entry.updated || '', reviewed: isoDay(), sources: (entry.sources || []).join(', '), always: !!entry.always,
      roles: (entry.roles || []).join(', '), markdown: entry.markdown ?? '',
    };
    let saved;
    try {
      saved = await put(`${api(key)}/entry`, toBody(values, entry.version));
    } catch (e) {
      announce.textContent = `Mark reviewed failed: ${e.message}`;
      toast(`Mark reviewed failed: ${e.message}`, true);
      return false;
    }
    toast(savedText(`Saved ${saved?.path || entry.path}.`, saved?.update));
    await loadTree();
    await select(entry.path, { force: true });
    announce.textContent = `Marked ${entry.path} reviewed`;
    return true;
  }

  // Asks first and names the entry and the entries that link to it; a failed DELETE leaves the entry open.
  async function removeEntry(entry, button) {
    const links = entry.linkedFrom || [];
    const body = [
      h('p', {}, 'Delete ', h('strong', {}, entry.title || entry.path), ' (', h('code', {}, entry.path), ')? The file is removed from the working copy; nothing is committed.'),
      links.length
        ? h('div', { class: 'kb-delete-links', 'data-part': 'kb-delete-links' },
          h('p', {}, links.length === 1 ? 'One entry links to it and its link will break:' : `${links.length} entries link to it and their links will break:`),
          h('ul', {}, links.map(l => h('li', {}, l.title || l.path, l.title ? h('span', { class: 'muted small' }, ` ${l.path}`) : null))))
        : h('p', { class: 'muted small', 'data-part': 'kb-delete-links' }, 'No other entry links to it.'),
    ];
    const ok = await ask({ title: 'Delete this entry?', body, confirm: 'Delete', danger: true });
    if (!ok) return;
    if (button) button.disabled = true;
    let deleted = null;
    try {
      deleted = await del(`${api(key)}/entry?path=${encodeURIComponent(entry.path)}&version=${encodeURIComponent(entry.version ?? '')}`);
    } catch (e) {
      if (button) button.disabled = false;
      announce.textContent = `Delete failed: ${e.message}`;
      toast(e.message, true);
      return;
    }
    toast(savedText(`Deleted ${entry.path}.`, deleted?.update));
    await loadTree();
    await select(null, { force: true });
    announce.textContent = `Deleted ${entry.path}`;
  }

  function editor(entry) {
    return renderEditor({
      entry, key, preset: page.preset, saveLabel: page.saveLabel,
      onDirty: dirty => { page.dirty = dirty; },
      onError: text => { announce.textContent = text; },
      onClose: () => { page.mode = 'read'; page.dirty = false; paintTree(); paintRight(); },
      onSaved: async saved => {
        toast(savedText(entry ? `Saved ${saved.path}.` : `Created ${saved.path}.`, saved.update));
        page.mode = 'read'; page.dirty = false;
        await loadTree();
        await select(saved.path, { force: true });
        announce.textContent = `${entry ? 'Saved' : 'Created'} ${saved.path}`;
      },
    });
  }

  // Unsaved edits are only dropped when the person says so.
  async function mayLeave() {
    if (!page.dirty) return true;
    const ok = await ask({ title: 'Discard the changes?', body: h('p', {}, 'The edits to this entry are not saved and will be lost.'), confirm: 'Discard', danger: true });
    if (ok) page.dirty = false;
    return ok;
  }

  async function startNew(preset = null) {
    if (!await mayLeave()) return;
    page.mode = 'new';
    page.preset = preset;
    paintTree();
    await paintRight();
    showEntry();
  }

  // The Ask row: the right pane becomes the Ask pane (route #/p/key/knowledge/ask); on a phone it is the entry screen.
  async function openAsk() {
    if (!await mayLeave()) return;
    page.mode = 'ask';
    page.selected = null;
    paintTree();
    try { history.replaceState(null, '', `#/p/${encodeURIComponent(key)}/knowledge/${ASK_ROUTE}`); } catch { /* no history in tests */ }
    await paintRight();
    showEntry();
  }

  async function openSkill() {
    if (!await mayLeave()) return;
    page.mode = 'skill';
    page.selected = null;
    paintTree();
    try { history.replaceState(null, '', entryHref(key, SKILL_ROUTE)); } catch { /* no history in tests */ }
    await paintRight();
    showEntry();
  }

  // Picking a row keeps the page (no new route), so the address only changes in place.
  // An entry (or `open`, for the proposals) shows the entry screen on a phone; otherwise the list stays.
  async function select(path, { force = false, open = false, mode = 'read' } = {}) {
    if (!force && !await mayLeave()) return;
    page.mode = mode;
    page.selected = path;
    paintTree();
    try { history.replaceState(null, '', path ? entryHref(key, path) : `#/p/${encodeURIComponent(key)}/knowledge`); } catch { /* no history in tests */ }
    await paintRight();
    if (path || open) showEntry(); else setScreen('list');
    // In one column (phone, narrow window) the right pane sits under the tree: bring the opened entry into view.
    if (path && globalThis.matchMedia?.('(max-width: 900px)').matches) right.scrollIntoView?.({ block: 'start' });
  }

  // Leaving the app or reloading with unsaved edits asks the browser to confirm.
  const beforeUnload = ev => { if (page.dirty) { ev.preventDefault(); ev.returnValue = ''; } };
  globalThis.addEventListener?.('beforeunload', beforeUnload);

  page.loading = true;
  paintLoading();
  // The starter entries are written once per project; a failure only means the tree shows what is there.
  try { await post(`${api(key)}/starters`); } catch { /* the tree below shows any real problem */ }
  await loadTree();
  await paintRight();
  return () => {
    globalThis.removeEventListener?.('beforeunload', beforeUnload);
    // Leaving the page cancels a question that is still running; the server stops its run when the request is aborted.
    askMemory.run?.controller.abort();
    askMemory.run = null;
    askPane?.destroy();
  };
}
