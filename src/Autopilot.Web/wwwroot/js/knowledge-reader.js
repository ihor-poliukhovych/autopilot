import { h } from './dom.js';
import { renderMarkdown } from './taskedit-editor.js';
import { kindLabel, STALE_DAYS, staleText } from './knowledge-tree.js';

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

/** A next-step bar above an entry (the D-087 style): a dot, a bold sentence, a muted line and one button. */
function entryBar(state, part, sentence, why, action) {
  return h('div', { class: `kb-nb ${state}`, 'data-part': part },
    h('div', { class: 'kb-nb-txt' }, h('b', {}, h('span', { class: 'kb-dot', 'aria-hidden': 'true' }), sentence), h('span', { class: 'kb-nb-why' }, why)),
    action ? h('div', { class: 'kb-nb-acts' }, action) : null);
}

// The bar of an entry nobody reviewed for a long time, with the one primary button of the reader.
function staleBar(stale, onMarkReviewed) {
  const why = stale.since
    ? `Older than ${STALE_DAYS} days. Read it, fix what is wrong, then mark it reviewed.`
    : 'This entry has no reviewed or updated date. Read it, fix what is wrong, then mark it reviewed.';
  const acts = h('div', { class: 'kb-nb-acts' });
  const bar = entryBar('wait', 'kb-stale-bar', staleText(stale), why, acts);
  let running = false;
  const button = h('button', { type: 'button', class: 'bt p', 'data-part': 'kb-mark-reviewed', onclick: async () => {
    if (running || !onMarkReviewed) return;
    running = true;
    bar.setAttribute('aria-busy', 'true');
    acts.replaceChildren(h('span', { class: 'kb-prop-busy', 'data-part': 'kb-stale-busy', role: 'status' },
      h('span', { class: 'spinner', 'aria-hidden': 'true' }), 'Saving to the pull request…'));
    let ok = false;
    try { ok = await onMarkReviewed(); } catch { ok = false; }
    if (ok) return; // the page reloads the entry
    running = false;
    bar.removeAttribute('aria-busy');
    acts.replaceChildren(button);
    button.focus?.();
  } }, 'Mark reviewed');
  acts.append(button);
  return bar;
}

/**
 * Read-only view of one entry (GET /kb/entry): kind and tags, the title with the actions, one line of facts, the
 * rendered markdown and the links to and from other entries. `known` is the set of entry paths; `onOpen(path)` opens
 * one. `actions` are the buttons next to the title (Edit and Delete). `pending` ({ label, url }) says a change to this
 * file waits in the knowledge pull request. A generated page and a pending one get a bar; a plain entry has none.
 * `stale` (a staleSince result, or null) adds the not-reviewed bar when there is no other bar; `onMarkReviewed()` saves
 * and resolves true on success, false after it told the person why it failed.
 */
export function renderEntry({ entry, key, known, onOpen, actions = [], pending = null, stale = null, onMarkReviewed = null }) {
  const taskLink = id => h('a', { href: `#/p/${encodeURIComponent(key)}/tasks/${encodeURIComponent(id)}` }, `#${id}`);
  const facts = [
    entry.status ? ['Status', h('b', {}, entry.status)] : null,
    entry.empty ? ['Size', `${entry.size ?? 0} bytes`] : entry.updated ? ['Updated', `updated ${entry.updated}`] : null,
    entry.folder ? ['Where', 'in your knowledge folder'] : null,
    entry.reviewed ? ['Reviewed', `reviewed ${entry.reviewed}`] : null,
    entry.always && !entry.folder ? ['Context', 'in the context of every task'] : null,
    entry.roles?.length ? ['Roles', `for ${entry.roles.join(', ')}`] : null,
    entry.sources?.length ? ['Sources', h('span', { class: 'kb-sources' }, 'from ', entry.sources.flatMap((id, i) => [i ? ' ' : '', taskLink(id)]))] : null,
  ].filter(Boolean);
  const source = entry.generated && entry.source
    ? h('a', { class: 'bt', 'data-part': 'kb-source', href: `#/p/${encodeURIComponent(key)}/${entry.source.route}` }, `Open ${entry.source.label}`)
    : null;
  const bar = entry.empty
    ? entryBar('info', 'kb-empty-bar', 'This file is empty', 'Agents do not get it, in prompts or search. Write in it on disk and reload the page to see it here.', null)
    : entry.generated
    ? entryBar('info', 'kb-generated-bar', 'Generated, read only', 'Built from the project every time it is opened; change it at its source.', source)
    : entry.home
      ? entryBar('info', 'kb-home-bar', 'Workspace home folder', `Every project reads this entry unless its settings say "home": false. Changes are saved straight to ${entry.home.file}, with no pull request. Agents cannot change it.`, null)
      : pending
      ? entryBar('chg', 'kb-pending-bar', `A change waits: ${pending.label}`, 'Agents read the merged version until it is merged.',
        pending.url ? h('a', { class: 'bt', href: pending.url, target: '_blank', rel: 'noopener' }, 'Open the pull request ↗') : null)
      : stale
        ? staleBar(stale, onMarkReviewed)
        : null;

  const body = h('div', { class: 'kb-body md', 'data-part': 'kb-body' });
  if (!entry.empty) body.innerHTML = renderMarkdown(linkEntries(entry.markdown, entry.path, known, key));
  // Links to other entries open here, in the same tab; every other link keeps opening in a new tab.
  body.querySelectorAll?.('a[href^="#/"]').forEach(a => a.removeAttribute('target'));
  body.addEventListener('click', ev => {
    const a = ev.target?.closest?.('a');
    const path = a && pathOfAddress(key, a.getAttribute('href'));
    if (path) { ev.preventDefault(); onOpen(path); }
  });

  return h('article', { class: 'card kb-entry', 'data-part': 'kb-reader', 'data-path': entry.path, 'aria-label': `Entry: ${entry.title || entry.path}` },
    h('header', { class: 'kb-entry-head' },
      h('div', { class: 'kb-entry-meta' },
        h('span', { class: 'kb-kind', 'data-part': 'kb-kind' }, kindLabel(entry.kind)),
        entry.empty ? h('span', { class: 'badge', 'data-part': 'kb-empty-badge' }, 'empty') : null,
        entry.generated ? h('span', { class: 'kb-generated', 'data-part': 'kb-generated', title: 'Built from the project settings and files every time it is opened. It cannot be edited here.' }, 'generated') : null,
        (entry.tags || []).filter(t => !(entry.generated && t === 'generated')).map(t => h('span', { class: 'kb-tag', 'data-part': 'kb-tag' }, t))),
      h('div', { class: 'kb-entry-title' },
        h('h1', {}, entry.title),
        actions.length ? h('span', { class: 'kb-entry-actions' }, actions) : null),
      facts.length ? h('p', { class: 'kb-facts', 'data-part': 'kb-facts' }, facts.flatMap(([k, v], i) => [i ? h('span', { class: 'kb-sep', 'aria-hidden': 'true' }, ' · ') : null, h('span', { 'data-fact': k }, v)])) : null,
      h('code', { class: 'kb-path' }, entry.folder?.file || entry.path)),
    bar,
    entry.hasFrontMatter === false && !entry.empty ? h('p', { class: 'kb-note' }, 'This file has no front matter; the title comes from its first heading.') : null,
    body,
    h('footer', { class: 'kb-entry-links' },
      linkList('Links to', 'kb-links-to', entry.linksTo || [], key, onOpen),
      linkList('Linked from', 'kb-linked-from', entry.linkedFrom || [], key, onOpen)));
}
