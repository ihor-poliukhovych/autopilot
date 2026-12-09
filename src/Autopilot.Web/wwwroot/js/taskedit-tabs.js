import { h, ago } from './dom.js';
import { post } from './api.js';

const BASE_TABS = ['History', 'Comments'];

/** One history row: time in a monospace element, the summary beside it, the detail below when there is one. */
export function historyRow(entry) {
  return h('li', { class: 'te-hist-row' },
    h('span', { class: 'te-hist-time mono' }, ago(entry.createdAt)),
    h('div', { class: 'te-hist-body' },
      h('span', { class: 'te-hist-text' }, entry.summary),
      entry.detail ? h('div', { class: 'te-hist-detail' }, entry.detail) : null));
}

export function historyPanel(entries) {
  const list = Array.isArray(entries) ? entries : [];
  if (!list.length) return h('p', { class: 'te-empty muted' }, 'No history yet.');
  return h('ul', { class: 'te-hist-list' }, list.map(historyRow));
}

function commentItem(c) {
  return h('li', { class: 'te-comment' },
    h('div', { class: 'te-comment-who' }, `${c.author} · ${ago(c.createdAt)}`),
    h('div', { class: 'te-comment-body' }, c.body));
}

/**
 * Comments list and composer. A comment posts at once through `postComment(text)`; it never touches the change store.
 * Returns the element with `add(comment)`.
 */
export function commentsPanel({ comments = [], postComment, now = () => new Date().toISOString() } = {}) {
  const items = Array.isArray(comments) ? [...comments] : [];
  const list = h('ul', { class: 'te-comment-list' });
  const empty = h('p', { class: 'te-empty muted' }, 'No comments yet.');
  const error = h('p', { class: 'te-comment-error', role: 'alert', hidden: true });
  const input = h('textarea', { class: 'te-comment-input', rows: '3', 'aria-label': 'New comment', placeholder: 'Write a comment' });
  const button = h('button', { type: 'button', class: 'bt p te-comment-post' }, 'Post');
  error.hidden = true;
  let inFlight = false;

  const draw = () => {
    list.textContent = '';
    list.append(...items.map(commentItem));
    list.hidden = !items.length;
    empty.hidden = items.length > 0;
  };
  const sync = () => { button.disabled = inFlight || !String(input.value || '').trim(); };
  const submit = async () => {
    const text = String(input.value || '').trim();
    if (inFlight || !text) return;
    inFlight = true; error.hidden = true; sync();
    try {
      const saved = await postComment(text);
      items.push(saved && saved.body ? saved : { author: 'you', body: text, createdAt: now() });
      input.value = '';
      draw();
    } catch (e) {
      error.textContent = (e && e.message) || 'Could not post the comment.';
      error.hidden = false;
    } finally { inFlight = false; sync(); }
  };
  button.addEventListener('click', submit);
  input.addEventListener('input', sync);
  draw(); sync();
  const el = h('div', { class: 'te-comments' }, empty, list,
    h('div', { class: 'te-composer' }, input, h('div', { class: 'te-composer-row' }, button)), error);
  el.add = c => { items.push(c); draw(); };
  return el;
}

/** The function that posts a comment: `postComment` when given, else the API. */
export function commentPoster({ project, number, postComment } = {}) {
  return postComment || (text => post(`/projects/${encodeURIComponent(project)}/tasks/${number}/comments`, { text }));
}

/** The History / Comments tabs strip. Only the active panel is visible. */
export function tabsStrip({ history = [], comments = [], project, number, postComment, initial = 'History', spec = null, investigation = null } = {}) {
  const TABS = [...BASE_TABS, ...(spec ? ['Spec'] : []), ...(investigation ? ['Investigation'] : [])];
  const poster = commentPoster({ project, number, postComment });
  const panels = { History: historyPanel(history), Comments: commentsPanel({ comments, postComment: poster }) };
  if (spec) panels.Spec = spec;
  if (investigation) panels.Investigation = investigation;
  const buttons = {};
  const bar = h('div', { class: 'te-tabs', role: 'tablist', 'aria-label': spec || investigation ? 'History, comments, spec and investigation' : 'History and comments' });
  const el = h('div', { class: 'te-tabs-strip', 'data-part': 'te-tabs' }, bar);
  let active = TABS.includes(initial) ? initial : TABS[0];

  const select = (name, focus) => {
    active = name;
    for (const t of TABS) {
      const on = t === name;
      buttons[t].setAttribute('aria-selected', String(on));
      buttons[t].setAttribute('tabindex', on ? '0' : '-1');
      buttons[t].className = 'te-tab' + (on ? ' active' : '');
      panels[t].hidden = !on;
    }
    if (focus) buttons[name].focus();
  };
  for (const t of TABS) {
    const id = `te-tab-${t.toLowerCase()}`;
    buttons[t] = h('button', { type: 'button', role: 'tab', id, 'aria-controls': id + '-panel', onclick: () => select(t, false),
      onkeydown: ev => {
        const i = TABS.indexOf(active);
        const to = ev.key === 'ArrowRight' ? TABS[(i + 1) % TABS.length]
          : ev.key === 'ArrowLeft' ? TABS[(i + TABS.length - 1) % TABS.length]
          : ev.key === 'Home' ? TABS[0] : ev.key === 'End' ? TABS[TABS.length - 1] : null;
        if (!to) return;
        if (ev.preventDefault) ev.preventDefault();
        select(to, true);
      } }, t);
    panels[t].setAttribute('role', 'tabpanel');
    panels[t].setAttribute('id', id + '-panel');
    panels[t].setAttribute('aria-labelledby', id);
    bar.append(buttons[t]);
  }
  el.append(...TABS.map(t => panels[t]));
  el.select = name => select(name, false);
  el.panels = panels;
  el.buttons = buttons;
  select(active, false);
  return el;
}
