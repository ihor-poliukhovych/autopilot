import { get, post } from './api.js';
import { h, clear, toast, emptyState, ask, badge } from './dom.js';
import { btn } from './buttons.js';
import { expandedStore } from './tree.js';
import { flattenEntries, renderKbTree } from './knowledge-tree.js';
import { savedText, pendingPaths, pendingLabel } from './kb-updates.js';
import { renderProposals } from './knowledge-proposals.js';
import { renderEditor } from './knowledge-editor.js';
import { createSearch } from './knowledge-search.js';
import { analysisAction } from './knowledge-analysis.js';
import { renderAsk, askIcon, createAskMemory } from './knowledge-ask.js';
import { createDecisionPanel } from './decisions-panel.js';
import { fileOfPath, recordPath, statusText, statusTone } from './decisions-model.js';
import { renderSkill, SKILL_ROUTE } from './knowledge-skill.js';
import { createBar } from './knowledge-bar.js';
import { buildGroups, workspaceInfo, folderInfo, staleEntries, statusRow } from './knowledge-groups.js';
import { paintEntry } from './knowledge-entry.js';

export { diffLines } from './knowledge-proposals.js';

const api = key => `/projects/${encodeURIComponent(key)}/kb`;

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
  const proposalsCount = h('span', { class: 'kb-nav-count', 'data-part': 'kb-proposals-count' });
  const bar = createBar({ base: api(key), page, phone, announce, proposalsCount, applyTree, paintTree, paintRight, focusProposals: () => proposalsBtn.focus() });
  const analysis = analysisAction({ key, onProposals: () => select(null, { open: true }) });
  // #859: creating is a real second choice, not the next step: "+ New entry" outlined, "Add skill" quiet.
  const skillBtn = btn({ label: 'Add skill', kind: 'text', attrs: { 'data-part': 'kb-add-skill' }, onclick: () => startNew({ kind: 'skill', folder: 'skills' }) });
  const newBtn = btn({ label: 'New entry', icon: 'plus', attrs: { 'data-part': 'kb-new' }, onclick: () => startNew() });
  top.append(
    h('div', { class: 'bar kb-bar' },
      h('div', { class: 'stats' }, bar.count, bar.waiting, bar.pendingBtn),
      h('div', { class: 'kb-actions' }, analysis.button, skillBtn, newBtn)),
    analysis.status, bar.pendingList);

  // The left column: search, the proposals row (this page's inbox), then the list; search results replace the list.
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

  // Until the first tree answer: a line in the bar and skeleton rows in place of the list.
  function paintLoading() {
    bar.paintLoading();
    treeBox.setAttribute('aria-busy', 'true');
    clear(treeBox).append(...[1, 2, 3].map(() => h('div', { class: 'skeleton' })));
  }

  function paintTree() {
    if (page.loading) return;
    treeBox.removeAttribute('aria-busy');
    bar.paint();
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
      groups: displayGroups(), selected: page.selected, expanded, onSelect: path => select(path), pendingPaths: pendingPaths(page.pending), pendingLabel: pendingLabel(page.pending), stale: staleEntries(page.entries),
      groupActions: decisionGroup ? { adr: newDecisionBtn } : {},
      groupExtras: { ...(decisionGroup ? { adr: statusRow(page.status, value => { page.status = value; paintTree(); }) } : {}), ...(page.workspace ? { workspace: workspaceInfo(page.workspace) } : {}), ...(page.folder ? { folder: folderInfo(page.folder) } : {}) },
      rowBadge: path => {
        const r = decisionOf(path);
        return r ? badge(statusText(r), statusTone(r.statusKind)) : null;
      },
    });
  }

  // ----- the Decisions group (task 832): the same records the old Decisions tab listed, with its actions -----
  const decisionOf = path => { const f = fileOfPath(path); return f ? decisions.state.items.find(r => r.file === f) ?? null : null; };
  // The tree groups, with the status chip of the Decisions group applied to its rows.
  function displayGroups() {
    if (!page.status) return page.groups;
    return page.groups.map(g => g.kind !== 'adr' ? g : { ...g, entries: g.entries.filter(e => decisionOf(e.path)?.statusKind === page.status) });
  }
  const newDecisionBtn = btn({ label: 'New decision', icon: 'plus', attrs: { 'data-part': 'dec-new' }, onclick: () => startNewDecision() });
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

  // One tree answer: the entries, what is pending and how many proposals wait (the proposals view also reports the
  // number after each decision).
  function applyTree(tree) {
    page.entries = flattenEntries(tree.roots);
    page.pending = tree.pending || null;
    page.saveLabel = tree.storage?.saveLabel || null;
    page.viewAt = tree.viewAt || null;
    page.skill = tree.projectSkill || null;
    page.checked = false;
    page.workspace = tree.workspace || null;
    page.folder = tree.folder || null;
    page.groups = buildGroups(tree, page);
    if (typeof tree.proposals === 'number') bar.showWaiting(tree.proposals);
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
      await renderProposals({ view: pane, key, titles, changed: loadTree, onCount: n => { if (n !== null) bar.showWaiting(n); }, onDirty: dirty => { page.dirty = dirty; } });
      return;
    }
    await paintEntry({ pane, key, base: api(key), page, announce, current: () => mine === drawn, editor, select, loadTree, paintRight });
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
