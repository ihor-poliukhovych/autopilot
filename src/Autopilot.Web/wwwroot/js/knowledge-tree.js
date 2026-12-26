import { h, clear } from './dom.js';

/**
 * The left tree of the Knowledge page: entries grouped by kind, one group row per kind with a count,
 * entry rows under it. Rows use the same classes as the Tasks tree (tree-row, tree-group, tree-title ...).
 */

// The order of the groups; a kind the server knows but this list does not goes last, in name order.
export const KIND_ORDER = ['rule', 'context', 'feature', 'epic', 'skill', 'glossary', 'adr', 'note'];
const LABELS = {
  system: 'System', workspace: 'Workspace', folder: 'Knowledge folder', rule: 'Rules', context: 'Context', feature: 'Features', epic: 'Epics', skill: 'Skills', glossary: 'Glossary', adr: 'Decisions', note: 'Notes',
};
export const kindLabel = kind => LABELS[kind] || (kind ? kind[0].toUpperCase() + kind.slice(1) : 'Other');

/** An entry counts as not reviewed when its newest date is more than this many days old. One constant, not a setting. */
export const STALE_DAYS = 60;

/** Local date as yyyy-MM-dd. */
export const isoDay = (d = new Date()) => `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;

/**
 * The 60-day rule. `entry` has `updated` and `reviewed` (yyyy-MM-dd or null); `today` is a Date or a yyyy-MM-dd text.
 * Returns { since: '<newer date>' } when today minus that date is more than STALE_DAYS, { since: null } when there is
 * no usable date, and null when the entry is fresh. A date that cannot be read counts as missing.
 */
export function staleSince(entry, today = new Date()) {
  const now = dayNumber(typeof today === 'string' ? today : isoDay(today));
  const dates = [entry?.reviewed, entry?.updated].filter(d => dayNumber(d) !== null).sort();
  if (!dates.length) return { since: null };
  const newest = dates[dates.length - 1];
  return now - dayNumber(newest) > STALE_DAYS ? { since: newest } : null;
}

/** The text of the marker and of the bar's sentence. */
export const staleText = stale => (stale?.since ? `Not reviewed since ${stale.since}` : 'Not reviewed yet');

/** Every entry under the roots of GET /kb/tree, depth first. */
export function flattenEntries(roots) {
  const out = [];
  const walk = n => {
    if (!n) return;
    if (n.type === 'entry') {
      const summary = typeof n.summary === 'string' && n.summary.trim() ? n.summary.trim() : null;
      const date = v => (typeof v === 'string' && v ? v : null);
      out.push({ path: n.path, title: n.title || n.name, kind: n.kind || 'note', tags: n.tags || [], summary, updated: date(n.updated), reviewed: date(n.reviewed) });
    }
    for (const c of n.children || []) walk(c);
  };
  for (const r of roots || []) walk(r);
  return out;
}

/** Groups by kind in KIND_ORDER, entries sorted by title (then path). Empty kinds are left out. */
export function groupByKind(entries) {
  const byKind = new Map();
  for (const e of entries) {
    if (!byKind.has(e.kind)) byKind.set(e.kind, []);
    byKind.get(e.kind).push(e);
  }
  const rank = k => { const i = KIND_ORDER.indexOf(k); return i < 0 ? KIND_ORDER.length : i; };
  return [...byKind.keys()]
    .sort((a, b) => rank(a) - rank(b) || a.localeCompare(b))
    .map(kind => ({
      kind, label: kindLabel(kind),
      entries: byKind.get(kind).sort((a, b) => a.title.localeCompare(b.title) || a.path.localeCompare(b.path)),
    }));
}

const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];

/** Whole days since 1970 for a yyyy-MM-dd string, or null when it is not a real date. */
function dayNumber(text) {
  const m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(typeof text === 'string' ? text : '');
  if (!m) return null;
  const [y, mo, d] = [Number(m[1]), Number(m[2]), Number(m[3])];
  const t = Date.UTC(y, mo - 1, d);
  const back = new Date(t);
  if (back.getUTCFullYear() !== y || back.getUTCMonth() !== mo - 1 || back.getUTCDate() !== d) return null;
  return Math.round(t / 86400000);
}
const dayOfDate = date => Math.round(Date.UTC(date.getFullYear(), date.getMonth(), date.getDate()) / 86400000);

/**
 * Entries whose `updated` is today or in the 6 days before it (7 calendar days), newest first, then by title and path.
 * `today` is a Date (the browser's local calendar day). No date, a bad date and a future date are left out.
 */
export function changedThisWeek(entries, today) {
  const t = dayOfDate(today);
  return entries
    .map(e => ({ e, day: dayNumber(e.updated) }))
    .filter(x => x.day !== null && x.day <= t && x.day >= t - 6)
    .sort((a, b) => b.day - a.day || a.e.title.localeCompare(b.e.title) || a.e.path.localeCompare(b.e.path))
    .map(x => x.e);
}

/** 'today', 'yesterday', else 'Dec 4' (fixed English month names). */
export function dateLabel(updated, today) {
  const day = dayNumber(updated);
  if (day === null) return '';
  const diff = dayOfDate(today) - day;
  if (diff === 0) return 'today';
  if (diff === 1) return 'yesterday';
  return `${MONTHS[Number(updated.slice(5, 7)) - 1]} ${Number(updated.slice(8, 10))}`;
}

const SVG = 'http://www.w3.org/2000/svg';
const PATHS = {
  group: 'M2.5 3.5h4l1.5 1.5h5.5v7.5h-11z',
  entry: 'M4.5 2h5l3 3v9h-8zM9.5 2v3h3M6.5 8h4M6.5 10.5h4',
};
function icon(name) {
  const svg = document.createElementNS(SVG, 'svg');
  svg.setAttribute('viewBox', '0 0 16 16');
  svg.setAttribute('width', '14');
  svg.setAttribute('height', '14');
  svg.setAttribute('aria-hidden', 'true');
  svg.setAttribute('class', `tree-icon tree-icon-${name === 'group' ? 'folder' : 'kb'}`);
  const p = document.createElementNS(SVG, 'path');
  p.setAttribute('d', PATHS[name]);
  p.setAttribute('fill', 'none');
  p.setAttribute('stroke', 'currentColor');
  p.setAttribute('stroke-width', '1.2');
  p.setAttribute('stroke-linejoin', 'round');
  svg.append(p);
  return svg;
}

/**
 * Draws the groups into `box`.
 * opts: groups, selected (path or null), expanded ({ get(kind), set(kind, open) }), onSelect(path),
 * pendingPaths (Set of paths that wait in the pull request) and pendingLabel (the dot's tooltip),
 * stale (Map of path -> staleSince result for the entries that get the amber dot),
 * groupActions ({ kind: element } buttons at the end of a group row), groupExtras ({ kind: element } drawn under the row of an
 * open group) and rowBadge(path) (an element after the title of a row, or null).
 */
export function renderKbTree(box, opts) {
  const { groups, expanded, onSelect } = opts;
  clear(box);
  box.classList.add('tree');
  box.classList.add('kb-tree');
  box.setAttribute('role', 'tree');
  box.setAttribute('aria-label', 'Knowledge entries by kind');
  const repaint = () => renderKbTree(box, opts);

  // The rows of a group that has its own folder tree (g.nodes, the Knowledge folder group): subfolders with a caret, files by depth.
  const hasSelected = n => n.path === opts.selected || (n.children || []).some(hasSelected);
  const drawNodes = (g, nodes, depth) => {
    for (const n of nodes) {
      if (n.type === 'folder') {
        const canOpen = !n.empty && (n.children || []).length > 0;
        const id = `${g.kind}:${n.path}`;
        const isOpen = canOpen && (hasSelected(n) || expanded.get(id));
        const toggle = () => { expanded.set(id, !isOpen); repaint(); };
        box.append(h('div', {
          class: 'tree-row tree-folder' + (n.empty ? ' is-empty' : ''), role: 'treeitem', tabindex: '0', 'aria-level': String(depth + 1), 'aria-expanded': canOpen ? String(isOpen) : null,
          'aria-label': `${n.name}${n.empty ? ', empty folder' : ''}`, 'data-path': n.path, style: `--depth:${depth}`,
          onclick: canOpen ? toggle : null,
          onkeydown: ev => {
            if (ev.target !== ev.currentTarget || !canOpen) return;
            if (ev.key === 'Enter' || ev.key === ' ' || (ev.key === 'ArrowRight' && !isOpen) || (ev.key === 'ArrowLeft' && isOpen)) { ev.preventDefault?.(); toggle(); }
          },
        },
        h('span', { class: 'tree-chevron', 'aria-hidden': 'true' }, canOpen ? (isOpen ? '▾' : '▸') : ''),
        icon('group'),
        h('span', { class: 'tree-title' }, n.name),
        n.empty ? h('span', { class: 'tree-tag', 'data-part': 'kb-empty-tag', title: 'No .md files in this folder' }, 'empty') : null));
        if (isOpen) drawNodes(g, n.children, depth + 1);
        continue;
      }
      const selected = n.path === opts.selected;
      const title = n.empty ? n.name : (n.title || n.name);
      box.append(h('div', {
        class: 'tree-row tree-entry' + (selected ? ' selected' : '') + (n.empty ? ' is-empty' : ''), role: 'treeitem', tabindex: '0', 'aria-level': String(depth + 1), 'aria-selected': String(selected),
        'aria-current': selected ? 'page' : null, 'aria-label': n.empty ? `${title}, empty` : null,
        'data-path': n.path, title: n.path, style: `--depth:${depth}`,
        onclick: () => onSelect(n.path),
        onkeydown: ev => { if (ev.target === ev.currentTarget && ev.key === 'Enter') onSelect(n.path); },
      },
      icon('entry'),
      h('span', { class: 'tree-title' }, title),
      n.empty ? h('span', { class: 'tree-tag', 'data-part': 'kb-empty-tag', title: n.size === 0 ? '0 bytes: not given to agents' : 'No text: not given to agents' }, 'empty') : null));
    }
  };

  for (const g of groups) {
    // A group that holds the selected entry is always drawn open, so the selection is never hidden.
    const holdsSelected = g.entries.some(e => e.path === opts.selected);
    const open = holdsSelected || expanded.get(g.kind);
    const toggle = () => { expanded.set(g.kind, !open); repaint(); };
    box.append(h('div', {
      class: 'tree-row tree-group', role: 'treeitem', tabindex: '0', 'aria-level': '1', 'aria-expanded': String(open), 'data-kind': g.kind, style: '--depth:0',
      onclick: toggle,
      onkeydown: ev => {
        if (ev.target !== ev.currentTarget) return;
        if (ev.key === 'Enter' || ev.key === ' ' || (ev.key === 'ArrowRight' && !open) || (ev.key === 'ArrowLeft' && open)) { ev.preventDefault?.(); toggle(); }
      },
    },
    h('span', { class: 'tree-chevron', 'aria-hidden': 'true' }, open ? '▾' : '▸'),
    icon('group'),
    h('span', { class: 'tree-title' }, g.label),
    h('span', { class: 'tree-count', 'aria-label': g.nodes ? `${g.count ?? g.entries.length} files` : `${g.entries.length} entries` }, String(g.nodes ? (g.count ?? g.entries.length) : g.entries.length)),
    opts.groupActions?.[g.kind] ? h('span', { class: 'tree-group-act', onclick: ev => ev.stopPropagation?.(), onkeydown: ev => ev.stopPropagation?.() }, opts.groupActions[g.kind]) : null));
    if (!open) continue;
    // Something that belongs to the open group and sits under its row (the status chips of the Decisions group).
    if (opts.groupExtras?.[g.kind]) box.append(opts.groupExtras[g.kind]);
    if (g.nodes) { drawNodes(g, g.nodes, 1); continue; }
    g.entries.forEach((e, i) => {
      const selected = e.path === opts.selected;
      const lastOfRecent = g.kind === 'recent' && i === g.entries.length - 1;
      const summary = typeof e.summary === 'string' && e.summary.trim() ? e.summary.trim() : null;
      box.append(h('div', {
        class: 'tree-row tree-entry' + (summary ? ' has-summary' : '') + (selected ? ' selected' : '') + (lastOfRecent ? ' kb-recent-end' : ''), role: 'treeitem', tabindex: '0', 'aria-level': '2', 'aria-selected': String(selected),
        'aria-current': selected ? 'page' : null,
        'data-path': e.path, title: summary || e.path, style: '--depth:1',
        onclick: () => onSelect(e.path),
        onkeydown: ev => { if (ev.target === ev.currentTarget && ev.key === 'Enter') onSelect(e.path); },
      },
      icon('entry'),
      summary
        ? h('span', { class: 'kb-entry-text' },
          h('span', { class: 'tree-title' }, e.title),
          h('span', { class: 'kb-entry-summary' }, summary))
        : h('span', { class: 'tree-title' }, e.title),
      // The whole title gets the row; tags are on the entry. A file that waits in the pull request gets a dot.
      opts.rowBadge?.(e.path) ?? null,
      opts.pendingPaths?.has(e.path)
        ? h('span', { class: 'kb-pdot', 'data-part': 'kb-pending-tag', role: 'img', title: opts.pendingLabel || 'Pending', 'aria-label': opts.pendingLabel || 'Pending' })
        : null,
      // Not reviewed for a long time: a small amber dot after the blue one. Not focusable; the reader bar says the same.
      opts.stale?.has(e.path)
        ? h('span', { class: 'kb-sdot', 'data-part': 'kb-stale-tag', role: 'img', title: staleText(opts.stale.get(e.path)), 'aria-label': staleText(opts.stale.get(e.path)) })
        : null,
      g.kind === 'recent' && e.updated
        ? h('span', { class: 'kb-date', 'data-part': 'kb-date', title: `Updated ${e.updated}` }, dateLabel(e.updated, opts.today || new Date()))
        : null));
    });
  }
}
