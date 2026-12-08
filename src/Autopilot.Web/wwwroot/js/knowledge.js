import { get, del, post, put } from './api.js';
import { h, clear, toast, emptyState, ask, svgIcon } from './dom.js';
import { btn } from './buttons.js';
import { expandedStore } from './tree.js';
import { changedThisWeek, flattenEntries, groupByKind, renderKbTree, staleSince, isoDay } from './knowledge-tree.js';
import { savedText, pendingNote, pendingPaths, pendingLabel } from './kb-updates.js';
import { renderProposals } from './knowledge-proposals.js';
import { renderEntry } from './knowledge-reader.js';
import { renderEditor, isEditable, toBody } from './knowledge-editor.js';
import { createSearch } from './knowledge-search.js';
import { analysisAction } from './knowledge-analysis.js';
import { renderAsk, askIcon, createAskMemory } from './knowledge-ask.js';

export { diffLines } from './knowledge-proposals.js';

const api = key => `/projects/${encodeURIComponent(key)}/kb`;
const PENCIL = 'M11 2.5 13.5 5 6 12.5H3.5V10z';

/** Address of an entry on the Knowledge page; the whole path is one encoded part. */
export const entryHref = (key, path) => `#/p/${encodeURIComponent(key)}/knowledge/${encodeURIComponent(path)}`;

/** The marker pathFromRest returns for the Ask pane (#/p/key/knowledge/ask). It is no entry path: entries live under a folder. */
export const ASK_ROUTE = 'ask';

/** The entry path in the route (#/p/key/knowledge/<path>), null for the proposals view, or ASK_ROUTE for the Ask pane. */
export function pathFromRest(rest) {
  const path = (rest || []).join('/');
  if (path === ASK_ROUTE) return ASK_ROUTE;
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

  // mode: 'read' (reader or proposals), 'edit' (the selected entry), 'new' (a new entry) or 'ask' (the Ask pane).
  const fromRoute = pathFromRest(ctx.rest);
  const page = { key, selected: fromRoute === ASK_ROUTE ? null : fromRoute, entries: [], groups: [], mode: fromRoute === ASK_ROUTE ? 'ask' : 'read', dirty: false, preset: null };
  if (page.selected || page.mode === 'ask') setScreen('entry');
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
  const treeBox = h('div', { 'data-part': 'kb-tree' });

  // The bar: counts on the left (entries, proposals that wait, changes pending in the pull request), actions on the right.
  const count = h('span', { 'data-part': 'kb-count' });
  const waiting = h('span', { class: 'hot', 'data-part': 'kb-waiting' });
  waiting.hidden = true;
  const pendingList = h('div', { class: 'kb-pending-list', id: 'kb-pending-list', 'data-part': 'kb-pending-box' });
  pendingList.hidden = true;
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
  const search = createSearch({ key, onOpen: path => select(path), onActive: on => { treeBox.hidden = on; proposalsBtn.hidden = on; askBtn.hidden = on; } });
  left.append(h('section', { class: 'card kb-tree-card' }, search.box, search.results, proposalsBtn, askBtn, treeBox));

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

  function paintTree() {
    clear(count).append(h('b', {}, String(page.entries.length)), ` ${page.entries.length === 1 ? 'entry' : 'entries'}`);
    const files = page.pending?.files?.length || 0;
    pendingBtn.hidden = !files;
    pendingBtn.textContent = files ? `${files} ${files === 1 ? 'change' : 'changes'} ${pendingLabel(page.pending).replace(/^Pending/, 'pending')} ▾` : '';
    clear(pendingList);
    const note = pendingNote(page.pending);
    if (note) pendingList.append(note); else pendingList.hidden = true;
    const system = page.groups.some(g => g.kind === 'system');
    proposalsBtn.setAttribute('aria-pressed', String(page.selected === null && page.mode !== 'new' && page.mode !== 'ask'));
    askBtn.setAttribute('aria-pressed', String(page.mode === 'ask'));
    if (!page.entries.length && !system) {
      clear(treeBox);
      treeBox.append(emptyState('Add Markdown files under docs/knowledge in the project and they show up here, grouped by kind.', null, 'No entries yet'));
      return;
    }
    renderKbTree(treeBox, { groups: page.groups, selected: page.selected, expanded, onSelect: path => select(path), pendingPaths: pendingPaths(page.pending), pendingLabel: pendingLabel(page.pending), stale: staleEntries() });
  }

  // The number of proposals that wait, read with the tree (the proposals view also reports it after each decision).
  async function loadWaiting() {
    try { showWaiting((await get(`${api(key)}/proposals`)).length); } catch { /* the proposals view shows the error */ }
  }

  async function loadTree() {
    loadWaiting();
    try {
      const tree = await get(`${api(key)}/tree`);
      page.entries = flattenEntries(tree.roots);
      page.pending = tree.pending || null;
      // The System group comes first: generated pages, read only, never counted as entries.
      const system = (tree.system || []).map(e => ({ path: e.path, title: e.title, kind: 'system', tags: e.tags || [] }));
      const recent = changedThisWeek(page.entries, new Date());
      page.groups = [
        ...(recent.length ? [{ kind: 'recent', label: 'Changed this week', entries: recent }] : []),
        ...(system.length ? [{ kind: 'system', label: 'System', entries: system }] : []),
        ...groupByKind(page.entries),
      ];
    } catch (e) {
      page.entries = []; page.groups = []; page.pending = null;
      toast(e.message, true);
    }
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
    if (page.mode === 'new') {
      clear(pane).append(editor(null));
      announce.textContent = 'New entry';
      return;
    }
    if (!page.selected) {
      clear(pane);
      announce.textContent = 'Knowledge proposals';
      const titles = new Map(page.entries.map(e => [e.path, e.title]));
      await renderProposals({ view: pane, key, titles, changed: loadTree, onCount: n => { if (n !== null) showWaiting(n); } });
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
    const edit = entry.generated ? null : h('button', {
      type: 'button', class: 'bt i', 'data-part': 'kb-edit', disabled: !editable,
      title: editable ? 'Edit this entry' : 'Decision records outside docs/knowledge are read only here', 'aria-label': 'Edit this entry',
      onclick: () => { page.mode = 'edit'; paintRight(); },
    }, svgIcon(PENCIL, 14, 16));
    // Only entries under docs/knowledge can be deleted here; decision records elsewhere get no Delete button.
    const remove = !entry.generated && editable
      ? btn({ label: 'Delete', kind: 'danger', attrs: { 'data-part': 'kb-delete' }, onclick: ev => removeEntry(entry, ev.currentTarget) })
      : null;
    const pending = pendingPaths(page.pending).has(entry.path) ? { label: pendingLabel(page.pending), url: page.pending?.url || null } : null;
    // Only entries this page can save get the not-reviewed bar.
    const stale = !entry.generated && editable ? staleSince(entry) : null;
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
      entry, key, preset: page.preset,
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

  // Picking a row keeps the page (no new route), so the address only changes in place.
  // An entry (or `open`, for the proposals) shows the entry screen on a phone; otherwise the list stays.
  async function select(path, { force = false, open = false } = {}) {
    if (!force && !await mayLeave()) return;
    page.mode = 'read';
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
