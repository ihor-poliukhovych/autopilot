import { get, del, put } from './api.js';
import { h, clear, toast, emptyState, ask, svgIcon } from './dom.js';
import { btn } from './buttons.js';
import { isoDay, staleSince } from './knowledge-tree.js';
import { savedText, pendingPaths, pendingLabel } from './kb-updates.js';
import { renderEntry } from './knowledge-reader.js';
import { isEditable, toBody } from './knowledge-editor.js';

const PENCIL = 'M11 2.5 13.5 5 6 12.5H3.5V10z';

/**
 * The right pane for one plain entry: reads it, then draws the editor (mode 'edit') or the reader with its Edit pencil
 * and Delete. `current()` says whether this draw is still the newest; a slow answer for an older pick is dropped.
 * `editor(entry)` makes the editor; `select`, `loadTree` and `paintRight` are the page's own steps.
 */
export async function paintEntry({ pane, key, base, page, announce, current, editor, select, loadTree, paintRight }) {
  let entry;
  try {
    entry = await get(`${base}/entry?path=${encodeURIComponent(page.selected)}`);
  } catch (e) {
    if (!current()) return;
    clear(pane).append(h('div', { class: 'card kb-pane' }, emptyState(e.message, null, 'Cannot open this entry'),
      h('p', { class: 'kb-pane-act' }, btn({ label: 'Show the proposals', onclick: () => select(null, { open: true }) }))));
    announce.textContent = 'Cannot open this entry';
    return;
  }
  if (!current()) return;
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
    ? btn({ label: 'Delete', kind: 'danger', attrs: { 'data-part': 'kb-delete' }, onclick: ev => removeEntry({ entry, button: ev.currentTarget, base, announce, loadTree, select }) })
    : null;
  const pending = pendingPaths(page.pending).has(entry.path) ? { label: pendingLabel(page.pending), url: page.pending?.url || null } : null;
  // Only entries this page can save get the not-reviewed bar.
  const stale = !entry.generated && !entry.home && editable ? staleSince(entry) : null;
  clear(pane).append(renderEntry({ entry, key, known, pending, stale, onMarkReviewed: () => markReviewed({ entry, base, announce, loadTree, select }), onOpen: path => select(path), actions: [edit, remove].filter(Boolean) }));
  announce.textContent = `Opened ${entry.title || entry.path}`;
}

// Saves the entry as it is with `reviewed` set to today, through the same PUT as the editor. True when it worked.
async function markReviewed({ entry, base, announce, loadTree, select }) {
  const values = {
    path: entry.path, title: entry.title || '', kind: entry.kind, tags: (entry.tags || []).join(', '), status: entry.status || '',
    updated: entry.updated || '', reviewed: isoDay(), sources: (entry.sources || []).join(', '), always: !!entry.always,
    roles: (entry.roles || []).join(', '), markdown: entry.markdown ?? '',
  };
  let saved;
  try {
    saved = await put(`${base}/entry`, toBody(values, entry.version));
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
async function removeEntry({ entry, button, base, announce, loadTree, select }) {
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
    deleted = await del(`${base}/entry?path=${encodeURIComponent(entry.path)}&version=${encodeURIComponent(entry.version ?? '')}`);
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
