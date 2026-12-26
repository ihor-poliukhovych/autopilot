import { h, clear } from './dom.js';

/**
 * Shared tree component (Tasks page now, Knowledge page next): one row anatomy, one indent, one legend.
 * Group row: drag handle, chevron, folder icon, title, count. Task row: drag handle, task icon, title, tags, state dot.
 */

const SVG = 'http://www.w3.org/2000/svg';
const ICONS = {
  folder: 'M2 4.5A1.5 1.5 0 0 1 3.5 3h3l1.5 1.5h4.5A1.5 1.5 0 0 1 14 6v5.5a1.5 1.5 0 0 1-1.5 1.5h-9A1.5 1.5 0 0 1 2 11.5z',
  task: 'M4 2.5h8a1 1 0 0 1 1 1v9a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1v-9a1 1 0 0 1 1-1zM5.5 6h5M5.5 8.5h5M5.5 11h3',
};

function icon(name) {
  const svg = document.createElementNS(SVG, 'svg');
  svg.setAttribute('viewBox', '0 0 16 16');
  svg.setAttribute('width', '14');
  svg.setAttribute('height', '14');
  svg.setAttribute('aria-hidden', 'true');
  svg.setAttribute('class', `tree-icon tree-icon-${name}`);
  const p = document.createElementNS(SVG, 'path');
  p.setAttribute('d', ICONS[name]);
  p.setAttribute('fill', name === 'folder' ? 'currentColor' : 'none');
  p.setAttribute('stroke', 'currentColor');
  p.setAttribute('stroke-width', '1.2');
  svg.append(p);
  return svg;
}

/** Status text from the API to the dot class: done green, working accent, needs a person amber, not started grey. */
export function dotClass(status) {
  switch (status) {
    case 'done': return 'dot-done';
    case 'in progress': return 'dot-working';
    case 'needs you': return 'dot-needs';
    default: return 'dot-idle';
  }
}

export const LEGEND = [['dot-done', 'done'], ['dot-working', 'working'], ['dot-needs', 'needs a person'], ['dot-idle', 'not started']];

export function legendRow(items = LEGEND) {
  return h('div', { class: 'tree-legend', 'data-part': 'tree-legend' },
    h('span', { class: 'tree-legend-title' }, 'TREE'),
    items.map(([cls, label]) => h('span', { class: 'tree-legend-item' }, h('span', { class: `tree-dot ${cls}`, 'aria-hidden': 'true' }), label)));
}

/** Expanded/collapsed state of groups, kept in localStorage under `storageKey` (a group is open unless saved as closed). */
export function expandedStore(storageKey, storage = globalThis.localStorage) {
  let closed = new Set();
  try { closed = new Set(JSON.parse(storage?.getItem(storageKey) || '[]').map(String)); } catch { /* unreadable: all open */ }
  const save = () => { try { storage?.setItem(storageKey, JSON.stringify([...closed])); } catch { /* storage full or blocked */ } };
  return {
    get: id => !closed.has(String(id)),
    set: (id, open) => { if (open) closed.delete(String(id)); else closed.add(String(id)); save(); },
  };
}

/** The "Ungrouped" node of the task tree: the server draws it around the tasks without a group; it is not a task. */
export const isUngrouped = node => !!node && node.kind === 'ungrouped';

/** The key a group's open state is remembered under. */
export const foldKey = node => (isUngrouped(node) ? 'ungrouped' : node.id);

/** A node may move to a group unless that is itself or one of its own descendants (null = top level is always fine). A group cannot go under Ungrouped. */
export function canMoveTo(nodes, id, parentId) {
  if (parentId === null || parentId === undefined) return true;
  const node = findNode(nodes, id);
  if (isUngrouped(findNode(nodes, parentId))) return !node?.counts;
  if (!node) return true;
  return String(node.id) !== String(parentId) && !inside(node).has(String(parentId));
}

export function findNode(nodes, id) {
  for (const n of nodes) {
    if (String(n.id) === String(id)) return n;
    const hit = findNode(n.children || [], id);
    if (hit) return hit;
  }
  return null;
}

function collectGroups(nodes, out = []) {
  for (const n of nodes) if (n.counts && !isUngrouped(n)) { out.push(n); collectGroups(n.children || [], out); }
  return out;
}

function inside(node, ids = new Set()) {
  for (const c of node.children || []) { ids.add(String(c.id)); inside(c, ids); }
  return ids;
}

function tags(node) {
  const out = [];
  if (node.parked) out.push(h('span', { class: 'tree-tag tag-parked pill warn' }, 'parked'));
  const dep = node.dependsOn;
  if (dep && (!Array.isArray(dep) || dep.length)) out.push(h('span', { class: 'tree-tag tag-depends', title: 'Depends on another task' }, Array.isArray(dep) ? `depends on ${dep.map(d => '#' + d).join(', ')}` : 'depends on'));
  return out;
}

/**
 * Renders the legend and the rows into `box`.
 * opts: nodes, expanded (get/set), selectedId, onSelect(id), onMove(id, parentId|null), onToggle(), extra(node) -> leading element for task rows,
 * badges(node) -> trailing elements, rowId(node) -> text prefix, legend.
 */
export function renderTree(box, opts) {
  const { nodes, expanded, onSelect, onMove } = opts;
  const groups = collectGroups(nodes);
  clear(box);
  box.classList.add('tree');
  box.setAttribute('role', 'tree');
  box.append(opts.legend === false ? '' : legendRow(opts.legendItems));

  const repaint = () => { renderTree(box, opts); opts.onRepaint?.(); };
  let menu = null;
  const closeMenu = () => { menu?.remove(); menu = null; };
  const openMenu = (row, node) => {
    closeMenu();
    const excluded = inside(node);
    const targets = groups.filter(g => String(g.id) !== String(node.id) && !excluded.has(String(g.id)));
    const picker = h('select', { 'aria-label': `Move #${node.id} to` },
      h('option', { value: '' }, 'Move to...'),
      h('option', { value: 'root' }, 'Top level'),
      targets.map(g => h('option', { value: String(g.id) }, `#${g.id} ${g.title}`)));
    picker.addEventListener('change', () => { if (picker.value) { const to = picker.value === 'root' ? null : Number(picker.value); closeMenu(); onMove(node.id, to); } });
    picker.addEventListener('keydown', ev => { if (ev.key === 'Escape') { closeMenu(); row.querySelector('.tree-menu-btn')?.focus(); } });
    menu = h('div', { class: 'tree-menu', role: 'menu' }, picker);
    row.after(menu);
    picker.focus();
  };

  const draw = (node, depth, parent) => {
    const isGroup = !!node.counts;
    const open = isGroup ? expanded.get(node.id) : false;
    const handle = h('span', { class: 'tree-handle', 'aria-hidden': 'true', title: 'Drag to move' }, '⋮⋮');
    const menuBtn = h('button', { type: 'button', class: 'tree-menu-btn', 'aria-label': `Row menu for #${node.id}: Move`, title: 'Move',
      onclick: ev => { ev.stopPropagation(); openMenu(ev.currentTarget.closest('.tree-row'), node); } }, '⋯');
    const common = {
      role: 'treeitem', 'data-id': String(node.id), 'data-depth': String(depth), style: `--depth:${depth}`, draggable: 'true', tabindex: '0',
      onclick: () => onSelect(node.id),
      onkeydown: ev => {
        if (ev.target !== ev.currentTarget) return;
        if (ev.key === 'Enter') onSelect(node.id);
        else if (ev.key === 'm' || ev.key === 'M') openMenu(ev.currentTarget, node);
        else if (isGroup && ev.key === 'ArrowRight' && !open) { expanded.set(node.id, true); repaint(); }
        else if (isGroup && ev.key === 'ArrowLeft' && open) { expanded.set(node.id, false); repaint(); }
      },
      ondragstart: ev => { ev.dataTransfer.setData('text/plain', String(node.id)); ev.dataTransfer.effectAllowed = 'move'; },
    };
    const frag = document.createDocumentFragment();
    if (isGroup) {
      const c = node.counts;
      const total = c.done + c.inProgress + c.needsYou + c.notStarted;
      frag.append(h('div', {
        ...common, class: 'tree-row tree-group', 'aria-expanded': String(open),
        ondragover: ev => { ev.preventDefault(); ev.stopPropagation(); ev.currentTarget.classList.add('drop-target'); },
        ondragleave: ev => ev.currentTarget.classList.remove('drop-target'),
        ondrop: ev => { ev.preventDefault(); ev.stopPropagation(); ev.currentTarget.classList.remove('drop-target'); const id = ev.dataTransfer.getData('text/plain'); if (id && canMoveTo(nodes, id, node.id)) onMove(id, node.id); },
      },
      handle,
      h('button', { type: 'button', class: 'tree-chevron', tabindex: '-1', 'aria-expanded': String(open), 'aria-label': `${open ? 'Collapse' : 'Expand'} #${node.id}`,
        onclick: ev => { ev.stopPropagation(); expanded.set(node.id, !open); repaint(); } }, open ? '▾' : '▸'),
      icon('folder'),
      h('span', { class: 'tree-title' }, `${opts.rowId ? opts.rowId(node) : ''}${node.title}`),
      tags(node),
      h('span', { class: 'tree-count', title: `${c.done} of ${total} done`, 'aria-label': `${total} tasks inside` }, String(total)),
      menuBtn));
      if (open) for (const child of node.children || []) frag.append(draw(child, depth + 1, node));
    } else {
      frag.append(h('div', { ...common, class: 'tree-row tree-task' },
        handle,
        opts.extra ? opts.extra(node) : null,
        icon('task'),
        h('span', { class: 'tree-title' }, `${opts.rowId ? opts.rowId(node) : ''}${node.title}`),
        tags(node),
        opts.badges ? opts.badges(node) : null,
        h('span', { class: `tree-dot ${dotClass(node.status)}`, role: 'img', 'aria-label': node.status, title: node.status }),
        menuBtn));
    }
    return frag;
  };

  // The root: dropping on the empty area under the rows moves to the top level.
  const rows = h('div', { class: 'tree-rows' }, ...nodes.map(n => draw(n, 0, null)));
  const root = h('div', { class: 'tree-root-drop', 'data-part': 'tree-root', title: 'Drop here to move to the top level',
    ondragover: ev => { ev.preventDefault(); ev.currentTarget.classList.add('drop-target'); },
    ondragleave: ev => ev.currentTarget.classList.remove('drop-target'),
    ondrop: ev => { ev.preventDefault(); ev.currentTarget.classList.remove('drop-target'); const id = ev.dataTransfer.getData('text/plain'); if (id) onMove(id, null); } }, 'Drop here for the top level');
  box.append(rows, root);
}
