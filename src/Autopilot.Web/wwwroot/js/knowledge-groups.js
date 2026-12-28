import { h } from './dom.js';
import { changedThisWeek, groupByKind, staleSince, KIND_ORDER, kindLabel } from './knowledge-tree.js';
import { isEditable } from './knowledge-editor.js';
import { STATUS_FILTERS } from './decisions-model.js';

// The tree data of the Knowledge page: the groups the tree draws and the extras under some group rows.

// ----- the Workspace group (task 923): what the home folder is, where it is and its content hash -----
export function workspaceInfo(ws) {
  return h('div', { class: 'kb-ws-info', 'data-part': 'kb-ws-info' },
    h('p', { class: 'muted small' }, 'Shared by every project unless it sets "home": false. Agents only read it.'),
    h('p', { class: 'small' }, h('span', { class: 'muted' }, 'Folder '), h('code', { 'data-part': 'kb-ws-folder' }, ws.folder)),
    ws.hash ? h('p', { class: 'small' }, h('span', { class: 'muted' }, 'Content hash '), h('code', { 'data-part': 'kb-ws-hash' }, ws.hash)) : null,
    ws.warning ? h('p', { class: 'small kb-ws-warn', role: 'alert', 'data-part': 'kb-ws-warning' }, ws.warning) : null);
}

// ----- the Knowledge folder group (task 1197): the folder a person set in Settings; agents only read it -----
export function folderInfo(f) {
  return h('div', { class: 'kb-ws-info', 'data-part': 'kb-folder-info' },
    h('p', { class: 'muted small' }, 'Your folder, set in Settings › Context and skills. Agents only read it; empty files are not given to them.'),
    h('p', { class: 'small' }, h('span', { class: 'muted' }, 'Folder '), h('code', { 'data-part': 'kb-folder-path' }, f.path)),
    f.hash ? h('p', { class: 'small' }, h('span', { class: 'muted' }, 'Content hash '), h('code', { 'data-part': 'kb-folder-hash' }, f.hash)) : null,
    f.warning ? h('p', { class: 'small kb-ws-warn', role: 'alert', 'data-part': 'kb-folder-warning' }, folderWarning(f)) : null);
}
// The warning of the server, with what to do next when the folder is not there.
const folderWarning = f => (f.exists ? f.warning : `${f.warning} Runs go on without it. Plug in the drive or change the path in Settings › Context and skills.`);
const filesOf = nodes => nodes.flatMap(n => (n.type === 'folder' ? filesOf(n.children || []) : [n]));

// Path -> staleSince result for the entries under docs/knowledge that were not reviewed for a long time.
export function staleEntries(entries) {
  const today = new Date();
  const out = new Map();
  for (const e of entries) {
    const s = isEditable(e.path) ? staleSince(e, today) : null;
    if (s) out.set(e.path, s);
  }
  return out;
}

// The chip row under the Decisions row: shown only while the group is open (the tree draws it then).
export function statusRow(status, onPick) {
  return h('div', { class: 'dec-chips', role: 'group', 'aria-label': 'Filter decisions by status', 'data-part': 'dec-status' },
    STATUS_FILTERS.map(([value, label]) => h('button', {
      type: 'button', class: 'dec-chip' + (status === value ? ' on' : ''), 'data-part': 'dec-chip', 'data-status': value, 'aria-pressed': String(status === value),
      onclick: () => onPick(value),
    }, value ? label : 'All')));
}

// The Decisions group is always there once the project has entries, so "New decision" has a place before the first record.
function withDecisions(groups, entries) {
  if (!entries.length || groups.some(g => g.kind === 'adr')) return groups;
  const at = groups.findIndex(g => KIND_ORDER.indexOf(g.kind) > KIND_ORDER.indexOf('adr') || KIND_ORDER.indexOf(g.kind) < 0);
  const empty = { kind: 'adr', label: kindLabel('adr'), entries: [] };
  return at < 0 ? [...groups, empty] : [...groups.slice(0, at), empty, ...groups.slice(at)];
}

/** The tree groups of one tree answer. `page` already holds the entries, the workspace and the folder of that answer. */
export function buildGroups(tree, page) {
  // The System group comes first: generated pages, read only, never counted as entries.
  const system = (tree.system || []).map(e => ({ path: e.path, title: e.title, kind: 'system', tags: e.tags || [] }));
  // The Workspace group sits next to it: the entries of the home folder, which are edited in place.
  const workspace = (page.workspace?.entries || []).map(e => ({ path: e.path, title: e.title, kind: e.kind || 'note', tags: e.tags || [] }));
  // The Knowledge folder group follows Workspace: drawn whenever the server sends it (even with no files or a warning), never without the setting.
  const folderFiles = page.folder ? filesOf(page.folder.nodes || []).map(n => ({ path: n.path, title: n.empty ? n.name : (n.title || n.name), kind: 'folder' })) : [];
  const recent = changedThisWeek(page.entries, new Date());
  return [
    ...(recent.length ? [{ kind: 'recent', label: 'Changed this week', entries: recent }] : []),
    ...(system.length ? [{ kind: 'system', label: 'System', entries: system }] : []),
    ...(page.workspace && (workspace.length || page.workspace.warning) ? [{ kind: 'workspace', label: 'Workspace', entries: workspace }] : []),
    ...(page.folder ? [{ kind: 'folder', label: 'Knowledge folder', entries: folderFiles, nodes: page.folder.nodes || [], count: page.folder.count ?? folderFiles.length }] : []),
    ...withDecisions(groupByKind(page.entries), page.entries),
  ];
}
