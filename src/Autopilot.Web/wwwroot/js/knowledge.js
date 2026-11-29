import { get } from './api.js';
import { h, clear, toast, emptyState } from './dom.js';
import { expandedStore } from './tree.js';
import { flattenEntries, groupByKind, renderKbTree } from './knowledge-tree.js';
import { renderProposals } from './knowledge-proposals.js';
import { renderEntry } from './knowledge-reader.js';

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

  const page = { key, selected: pathFromRest(ctx.rest), entries: [], groups: [] };
  const expanded = expandedStore(`autopilot.kb.closed.${key}`);
  const treeBox = h('div', { 'data-part': 'kb-tree' });
  const count = h('span', { class: 'muted small', 'data-part': 'kb-count' });
  const proposalsBtn = h('button', { type: 'button', class: 'sm', 'data-part': 'kb-proposals-btn', onclick: () => select(null) }, 'Proposals');
  left.append(h('section', { class: 'card kb-tree-card' },
    h('div', { class: 'kb-head' }, h('h2', {}, 'Knowledge'), count, h('span', { class: 'kb-head-actions' }, proposalsBtn)),
    treeBox));

  function paintTree() {
    count.textContent = `${page.entries.length} ${page.entries.length === 1 ? 'entry' : 'entries'}`;
    proposalsBtn.setAttribute('aria-pressed', String(page.selected === null));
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
    const known = new Set(page.entries.map(x => x.path));
    clear(right).append(renderEntry({ entry, key, known, onOpen: path => select(path) }));
  }

  // Picking a row keeps the page (no new route), so the address only changes in place.
  async function select(path) {
    page.selected = path;
    paintTree();
    try { history.replaceState(null, '', path ? entryHref(key, path) : `#/p/${encodeURIComponent(key)}/knowledge`); } catch { /* no history in tests */ }
    await paintRight();
  }

  page.select = select;
  await loadTree();
  await paintRight();
}
