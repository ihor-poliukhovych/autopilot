import { h, clear } from './dom.js';

/**
 * The left tree of the Knowledge page: entries grouped by kind, one group row per kind with a count,
 * entry rows under it. Rows use the same classes as the Tasks tree (tree-row, tree-group, tree-title ...).
 */

// The order of the groups; a kind the server knows but this list does not goes last, in name order.
export const KIND_ORDER = ['rule', 'context', 'feature', 'epic', 'skill', 'glossary', 'adr', 'note'];
const LABELS = {
  system: 'System', rule: 'Rules', context: 'Context', feature: 'Features', epic: 'Epics', skill: 'Skills', glossary: 'Glossary', adr: 'Decisions (ADR)', note: 'Notes',
};
export const kindLabel = kind => LABELS[kind] || (kind ? kind[0].toUpperCase() + kind.slice(1) : 'Other');

/** An entry counts as not reviewed when its newest date is more than this many days old. One constant, not a setting. */
export const STALE_DAYS = 60;

const DAY_MS = 86400000;
const dayNumber = text => {
  const m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(String(text ?? '').trim());
  if (!m) return null;
  const t = Date.UTC(+m[1], +m[2] - 1, +m[3]);
  const d = new Date(t);
  // 2026-02-30 is not a date: the round trip must give the same day.
  return d.getUTCFullYear() === +m[1] && d.getUTCMonth() === +m[2] - 1 && d.getUTCDate() === +m[3] ? t / DAY_MS : null;
};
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
      out.push({ path: n.path, title: n.title || n.name, kind: n.kind || 'note', tags: n.tags || [], summary, updated: n.updated ?? null, reviewed: n.reviewed ?? null });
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
 * stale (Map of path -> staleSince result for the entries that get the amber dot).
 */
export function renderKbTree(box, opts) {
  const { groups, expanded, onSelect } = opts;
  clear(box);
  box.classList.add('tree');
  box.classList.add('kb-tree');
  box.setAttribute('role', 'tree');
  box.setAttribute('aria-label', 'Knowledge entries by kind');
  const repaint = () => renderKbTree(box, opts);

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
    h('span', { class: 'tree-count', 'aria-label': `${g.entries.length} entries` }, String(g.entries.length))));
    if (!open) continue;
    for (const e of g.entries) {
      const selected = e.path === opts.selected;
      const summary = typeof e.summary === 'string' && e.summary.trim() ? e.summary.trim() : null;
      box.append(h('div', {
        class: 'tree-row tree-entry' + (summary ? ' has-summary' : '') + (selected ? ' selected' : ''), role: 'treeitem', tabindex: '0', 'aria-level': '2', 'aria-selected': String(selected),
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
      opts.pendingPaths?.has(e.path)
        ? h('span', { class: 'kb-pdot', 'data-part': 'kb-pending-tag', role: 'img', title: opts.pendingLabel || 'Pending', 'aria-label': opts.pendingLabel || 'Pending' })
        : null,
      // Not reviewed for a long time: a small amber dot after the blue one. Not focusable; the reader bar says the same.
      opts.stale?.has(e.path)
        ? h('span', { class: 'kb-sdot', 'data-part': 'kb-stale-tag', role: 'img', title: staleText(opts.stale.get(e.path)), 'aria-label': staleText(opts.stale.get(e.path)) })
        : null));
    }
  }
}
