import { get, del } from './api.js';
import { h, clear, toast, emptyState, ask } from './dom.js';
import { expandedStore } from './tree.js';
import { flattenEntries, groupByKind, renderKbTree } from './knowledge-tree.js';
import { renderProposals } from './knowledge-proposals.js';
import { renderEntry } from './knowledge-reader.js';
import { renderEditor, isEditable } from './knowledge-editor.js';
import { createSearch } from './knowledge-search.js';

export { diffLines } from './knowledge-proposals.js';

const api = key => `/projects/${encodeURIComponent(key)}/kb`;

/** Address of an entry on the Knowledge page; the whole path is one encoded part. */
export const entryHref = (key, path) => `#/p/${encodeURIComponent(key)}/knowledge/${encodeURIComponent(path)}`;

/** The entry path in the route (#/p/key/knowledge/<path>), or null for the proposals view. */
export function pathFromRest(rest) {
  const path = (rest || []).join('/');
  return !path || path === 'proposals' ? null : path;
}

/**
 * The Knowledge page: a 340px left column with the entries grouped by kind, and the right pane.
 * The right pane reads the selected entry; without one it shows the proposals waiting for a person.
 */
export async function render(ctx) {
  const { view, key } = ctx;
  const left = h('div', { class: 'app-left stack', 'data-part': 'kb-left' });
  const right = h('div', { class: 'app-right', 'data-part': 'kb-right' });
  view.append(h('div', { class: 'app-layout kb-layout', 'data-page': 'knowledge' }, left, right));

  // mode: 'read' (reader or proposals), 'edit' (the selected entry) or 'new' (a new entry).
  const page = { key, selected: pathFromRest(ctx.rest), entries: [], groups: [], mode: 'read', dirty: false };
  const expanded = expandedStore(`autopilot.kb.closed.${key}`);
  const treeBox = h('div', { 'data-part': 'kb-tree' });
  const count = h('span', { class: 'muted small', 'data-part': 'kb-count' });
  const proposalsBtn = h('button', { type: 'button', class: 'sm', 'data-part': 'kb-proposals-btn', onclick: () => select(null) }, 'Proposals');
  // While the search box holds text its results take the place of the tree; a picked result opens in the reader.
  const search = createSearch({ key, onOpen: path => select(path), onActive: on => { treeBox.hidden = on; } });
  const newBtn = h('button', { type: 'button', class: 'sm primary', 'data-part': 'kb-new', onclick: () => startNew() }, 'New entry');
  left.append(h('section', { class: 'card kb-tree-card' },
    h('div', { class: 'kb-head' }, h('h2', {}, 'Knowledge'), count, h('span', { class: 'kb-head-actions' }, proposalsBtn, newBtn)),
    search.box, search.results, treeBox));

  function paintTree() {
    count.textContent = `${page.entries.length} ${page.entries.length === 1 ? 'entry' : 'entries'}`;
    proposalsBtn.setAttribute('aria-pressed', String(page.selected === null && page.mode !== 'new'));
    if (!page.entries.length) {
      clear(treeBox);
      treeBox.append(emptyState('Add Markdown files under docs/knowledge in the project and they show up here, grouped by kind.', null, 'No entries yet'));
      return;
    }
    renderKbTree(treeBox, { groups: page.groups, selected: page.selected, expanded, onSelect: path => select(path) });
  }

  async function loadTree() {
    try {
      const tree = await get(`${api(key)}/tree`);
      page.entries = flattenEntries(tree.roots);
      page.groups = groupByKind(page.entries);
    } catch (e) {
      page.entries = []; page.groups = [];
      toast(e.message, true);
    }
    paintTree();
  }

  // Only the newest pick may draw the right pane: a slow answer for an older pick is dropped.
  let drawn = 0;
  async function paintRight() {
    const mine = ++drawn;
    if (page.mode === 'new') {
      clear(right).append(editor(null));
      return;
    }
    if (!page.selected) {
      clear(right);
      await renderProposals({ view: right, key, changed: loadTree });
      return;
    }
    let entry;
    try {
      entry = await get(`${api(key)}/entry?path=${encodeURIComponent(page.selected)}`);
    } catch (e) {
      if (mine !== drawn) return;
      clear(right).append(h('div', { class: 'card' }, emptyState(e.message, { label: 'Show proposals', onclick: () => select(null) }, 'Cannot open this entry')));
      return;
    }
    if (mine !== drawn) return;
    if (page.mode === 'edit' && isEditable(entry.path)) { clear(right).append(editor(entry)); return; }
    page.mode = 'read';
    const known = new Set(page.entries.map(x => x.path));
    const edit = isEditable(entry.path)
      ? h('button', { type: 'button', class: 'sm', 'data-part': 'kb-edit', onclick: () => { page.mode = 'edit'; paintRight(); } }, 'Edit')
      : h('button', { type: 'button', class: 'sm', 'data-part': 'kb-edit', disabled: true, title: 'Decision records outside docs/knowledge are read only here' }, 'Edit');
    // Only entries under docs/knowledge can be deleted here; decision records elsewhere get no Delete button.
    const remove = isEditable(entry.path)
      ? h('button', { type: 'button', class: 'sm danger', 'data-part': 'kb-delete', onclick: ev => removeEntry(entry, ev.currentTarget) }, 'Delete')
      : null;
    clear(right).append(renderEntry({ entry, key, known, onOpen: path => select(path), actions: remove ? [edit, remove] : [edit] }));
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
    try {
      await del(`${api(key)}/entry?path=${encodeURIComponent(entry.path)}&version=${encodeURIComponent(entry.version ?? '')}`);
    } catch (e) {
      if (button) button.disabled = false;
      toast(e.message, true);
      return;
    }
    toast(`Deleted ${entry.path} (not committed).`);
    await loadTree();
    await select(null, { force: true });
  }

  function editor(entry) {
    return renderEditor({
      entry, key,
      onDirty: dirty => { page.dirty = dirty; },
      onClose: () => { page.mode = 'read'; page.dirty = false; paintTree(); paintRight(); },
      onSaved: async saved => {
        toast(entry ? `Saved ${saved.path} (not committed).` : `Created ${saved.path} (not committed).`);
        page.mode = 'read'; page.dirty = false;
        await loadTree();
        await select(saved.path, { force: true });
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

  async function startNew() {
    if (!await mayLeave()) return;
    page.mode = 'new';
    paintTree();
    await paintRight();
  }

  // Picking a row keeps the page (no new route), so the address only changes in place.
  async function select(path, { force = false } = {}) {
    if (!force && !await mayLeave()) return;
    page.mode = 'read';
    page.selected = path;
    paintTree();
    try { history.replaceState(null, '', path ? entryHref(key, path) : `#/p/${encodeURIComponent(key)}/knowledge`); } catch { /* no history in tests */ }
    await paintRight();
    // In one column (phone, narrow window) the right pane sits under the tree: bring the opened entry into view.
    if (path && globalThis.matchMedia?.('(max-width: 900px)').matches) right.scrollIntoView?.({ block: 'start' });
  }

  // Leaving the app or reloading with unsaved edits asks the browser to confirm.
  const beforeUnload = ev => { if (page.dirty) { ev.preventDefault(); ev.returnValue = ''; } };
  globalThis.addEventListener?.('beforeunload', beforeUnload);

  await loadTree();
  await paintRight();
  return () => globalThis.removeEventListener?.('beforeunload', beforeUnload);
}
