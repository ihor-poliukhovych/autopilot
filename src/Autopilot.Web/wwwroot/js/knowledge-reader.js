import { h, badge } from './dom.js';
import { renderMarkdown } from './taskedit-editor.js';
import { kindLabel } from './knowledge-tree.js';

const entryAddress = (key, path) => `#/p/${encodeURIComponent(key)}/knowledge/${encodeURIComponent(path)}`;

/**
 * The project path a relative markdown link in `fromPath` points to, or null when it is not a link to a .md file
 * inside the project (web links, anchors, absolute paths and links that climb above the project root).
 */
export function resolveLink(fromPath, href) {
  let raw = String(href ?? '').trim().replace(/^<|>$/g, '');
  if (!raw || raw.startsWith('#') || raw.startsWith('/') || /^[a-zA-Z][a-zA-Z0-9+.-]*:/.test(raw)) return null;
  const cut = raw.search(/[#?]/);
  if (cut >= 0) raw = raw.slice(0, cut);
  try { raw = decodeURIComponent(raw); } catch { return null; }
  if (!/\.md$/i.test(raw)) return null;
  const parts = fromPath.includes('/') ? fromPath.slice(0, fromPath.lastIndexOf('/')).split('/') : [];
  for (const seg of raw.replace(/\\/g, '/').split('/')) {
    if (seg === '' || seg === '.') continue;
    if (seg !== '..') parts.push(seg);
    else if (!parts.length) return null;
    else parts.pop();
  }
  return parts.join('/');
}

/** Rewrites links to known entries into page addresses, so they open in the reader. Other links stay as written. */
export function linkEntries(markdown, fromPath, known, key) {
  return String(markdown ?? '').replace(/\[([^\]\n]+)\]\(([^)\s]+)\)/g, (whole, label, href) => {
    const target = resolveLink(fromPath, href);
    return target && known.has(target) ? `[${label}](${entryAddress(key, target)})` : whole;
  });
}

/** The entry path of a page address made by linkEntries, or null. */
export function pathOfAddress(key, href) {
  const prefix = `#/p/${encodeURIComponent(key)}/knowledge/`;
  if (!href || !href.startsWith(prefix)) return null;
  try { return decodeURIComponent(href.slice(prefix.length)); } catch { return null; }
}

function linkList(title, part, items, key, onOpen) {
  return h('div', { class: 'kb-links', 'data-part': part },
    h('h3', {}, title),
    items.length
      ? h('ul', {}, items.map(l => h('li', {},
        h('a', { href: entryAddress(key, l.path), onclick: ev => { ev.preventDefault(); onOpen(l.path); } }, l.title || l.path),
        ' ', h('span', { class: 'muted small' }, kindLabel(l.kind)))))
      : h('p', { class: 'muted small' }, 'None.'));
}

/**
 * Read-only view of one entry (GET /kb/entry): title, kind, tags, the facts of the front matter, the rendered
 * markdown and the links to and from other entries. `known` is the set of entry paths; `onOpen(path)` opens one.
 * `actions` are extra buttons for the header (the editor adds Edit).
 */
export function renderEntry({ entry, key, known, onOpen, actions = [] }) {
  const facts = [
    entry.status ? ['Status', entry.status] : null,
    entry.updated ? ['Updated', entry.updated] : null,
    entry.reviewed ? ['Reviewed', entry.reviewed] : null,
    entry.always ? ['Context', 'added to every task'] : null,
    entry.roles?.length ? ['Roles', entry.roles.join(', ')] : null,
  ].filter(Boolean);

  const body = h('div', { class: 'kb-body md', 'data-part': 'kb-body' });
  body.innerHTML = renderMarkdown(linkEntries(entry.markdown, entry.path, known, key));
  // Links to other entries open here, in the same tab; every other link keeps opening in a new tab.
  body.querySelectorAll?.('a[href^="#/"]').forEach(a => a.removeAttribute('target'));
  body.addEventListener('click', ev => {
    const a = ev.target?.closest?.('a');
    const path = a && pathOfAddress(key, a.getAttribute('href'));
    if (path) { ev.preventDefault(); onOpen(path); }
  });

  return h('article', { class: 'card kb-entry', 'data-part': 'kb-reader', 'data-path': entry.path, 'aria-label': `Entry: ${entry.title || entry.path}` },
    h('header', { class: 'kb-entry-head' },
      h('div', { class: 'kb-entry-title' },
        h('h1', {}, entry.title),
        actions.length ? h('span', { class: 'kb-entry-actions' }, actions) : null),
      h('div', { class: 'kb-entry-meta' },
        badge(kindLabel(entry.kind), 'info'),
        entry.generated ? h('span', { class: 'kb-generated', 'data-part': 'kb-generated', title: 'Built from the project settings and files every time it is opened. It cannot be edited here.' }, 'generated') : null,
        entry.generated && entry.source ? h('a', { class: 'kb-source', 'data-part': 'kb-source', href: `#/p/${encodeURIComponent(key)}/${entry.source.route}` }, 'Open source: ' + entry.source.label) : null,
        (entry.tags || []).map(t => h('span', { class: 'kb-tag', 'data-part': 'kb-tag' }, t)),
        h('code', { class: 'kb-path' }, entry.path))),
    facts.length ? h('dl', { class: 'kb-facts' }, facts.map(([k, v]) => [h('dt', {}, k), h('dd', {}, v)])) : null,
    entry.sources?.length ? h('p', { class: 'small kb-sources' }, 'From tasks ',
      entry.sources.flatMap((id, i) => [i ? ', ' : '', h('a', { href: `#/p/${encodeURIComponent(key)}/tasks/${encodeURIComponent(id)}` }, `#${id}`)])) : null,
    entry.hasFrontMatter === false ? h('p', { class: 'muted small' }, 'This file has no front matter; the title comes from its first heading.') : null,
    body,
    h('footer', { class: 'kb-entry-links' },
      linkList('Links to', 'kb-links-to', entry.linksTo || [], key, onOpen),
      linkList('Linked from', 'kb-linked-from', entry.linkedFrom || [], key, onOpen)));
}
