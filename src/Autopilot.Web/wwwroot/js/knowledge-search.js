import { get } from './api.js';
import { h, clear } from './dom.js';
import { kindLabel } from './knowledge-tree.js';

/** The snippet segments of GET /kb/search ({ text, match }) as text and <mark> nodes; a plain string stays text. */
export function snippetParts(snippet) {
  if (Array.isArray(snippet)) return snippet.map(s => (s.match ? h('mark', {}, s.text) : String(s.text ?? '')));
  return [String(snippet ?? '')];
}

/** Snippet text where [ and ] wrap the matched words (the marks "kb search" prints), as text and <mark> nodes. */
export function bracketParts(snippet) {
  const out = [];
  const re = /\[([^[\]]*)\]/g;
  let last = 0;
  let m;
  const text = String(snippet ?? '');
  while ((m = re.exec(text))) {
    if (m.index > last) out.push(text.slice(last, m.index));
    if (m[1]) out.push(h('mark', {}, m[1]));
    last = re.lastIndex;
  }
  if (last < text.length) out.push(text.slice(last));
  return out;
}

/**
 * The search box over the tree. While it holds text, `results` shows the ranked entries with their snippets
 * in place of the tree; `onActive(bool)` says when to hide or show the tree; `onOpen(path)` opens a result.
 * Returns { box, results, clear() }.
 */
export function createSearch({ key, onOpen, onActive, delay = 250 }) {
  const input = h('input', { type: 'search', class: 'kb-search-input', 'data-part': 'kb-search', placeholder: 'Search the knowledge base',
    'aria-label': 'Search the knowledge base', autocomplete: 'off', spellcheck: 'false' });
  const status = h('p', { class: 'kb-search-status muted small', role: 'status', 'data-part': 'kb-search-status' });
  const list = h('ul', { class: 'kb-hits', 'data-part': 'kb-hits', 'aria-label': 'Search results' });
  const results = h('div', { class: 'kb-search-results', 'data-part': 'kb-search-results', role: 'region', 'aria-label': 'Knowledge search results' }, status, list);
  results.hidden = true;
  const box = h('div', { class: 'kb-search', role: 'search', 'aria-label': 'Knowledge search' }, input);

  let timer = null;
  let asked = 0;
  let active = false;
  const setActive = on => { if (on !== active) { active = on; results.hidden = !on; onActive?.(on); } };

  async function run() {
    const q = input.value.trim();
    const mine = ++asked;
    if (!q) { clear(list); status.textContent = ''; setActive(false); return; }
    setActive(true);
    status.textContent = 'Searching…';
    let data;
    try { data = await get(`/projects/${encodeURIComponent(key)}/kb/search?q=${encodeURIComponent(q)}`); }
    catch (e) { if (mine === asked) { clear(list); status.textContent = e.message; } return; }
    if (mine !== asked) return;
    clear(list);
    const hits = data.results || [];
    status.textContent = hits.length ? `${hits.length} ${hits.length === 1 ? 'result' : 'results'} for “${q}”` : `Nothing found for “${q}”.`;
    for (const r of hits) {
      list.append(h('li', {},
        h('button', { type: 'button', class: 'kb-hit', 'data-path': r.path, title: r.path, onclick: () => onOpen(r.path) },
          h('span', { class: 'kb-hit-head' },
            h('span', { class: 'kb-hit-title' }, r.title || r.path),
            h('span', { class: 'kb-hit-kind' }, kindLabel(r.kind))),
          r.heading && r.heading !== r.title ? h('span', { class: 'kb-hit-heading' }, r.heading) : null,
          h('span', { class: 'kb-hit-snippet' }, snippetParts(r.snippet)))));
    }
  }

  const schedule = () => { clearTimeout(timer); timer = setTimeout(run, delay); };
  input.addEventListener('input', schedule);
  input.addEventListener('keydown', ev => {
    if (ev.key === 'Escape') { input.value = ''; run(); }
    else if (ev.key === 'Enter') { clearTimeout(timer); run(); }
    else if (ev.key === 'ArrowDown') { const first = list.querySelector('button'); if (first) { ev.preventDefault?.(); first.focus(); } }
  });

  return { box, results, input, clear: () => { input.value = ''; run(); } };
}
