// The comments of a task as a thread (task 652): an avatar and a name for each author, the kind (answer, decision, note),
// the time, the text as Markdown (the shared renderer of task 651); a long comment is cut to two lines with "Show more".
import { h } from './dom.js';
import { renderMarkdownNodes } from './markdown.js';

const ANSWER = /^\s*Answer to the triage question:?\s*/i;
const LONG = 220;

/** Who wrote it: the display name and the style of the avatar. `you` is the name of the person using the page. */
export function authorOf(author, you) {
  const name = String(author || '').trim();
  if (/master/i.test(name)) return { name: 'Pool master', cls: 'master' };
  if (/triage/i.test(name)) return { name: 'Triage', cls: 'triage' };
  if (/implement/i.test(name)) return { name: 'Implementer', cls: 'implementer' };
  if (/review/i.test(name)) return { name: 'Reviewer', cls: 'reviewer' };
  if (/autopilot|pool|bot|agent|system/i.test(name)) return { name: name || 'Autopilot', cls: 'master' };
  return { name: !you || name.toLowerCase() === String(you).toLowerCase() ? 'You' : name, cls: 'person' };
}

/** answer, decision or note, from the text and the author. */
export function kindOf(body, who) {
  if (ANSWER.test(body)) return 'answer';
  if (/^\s*(\*\*)?(decision|option \d)/i.test(body) || (who.cls === 'master' && /decid|decision|option \d/i.test(String(body).slice(0, 80)))) return 'decision';
  return 'note';
}

const initials = name => name.split(/\s+/).filter(Boolean).slice(0, 2).map(w => w[0].toUpperCase()).join('') || '?';

function comment(c, { you, when }) {
  const who = authorOf(c.author, you);
  const kind = kindOf(c.body, who);
  const text = String(c.body || '').replace(ANSWER, '');
  const long = text.length > LONG || text.split('\n').length > 3;
  const body = h('div', { class: `body md${long ? ' clamp' : ''}` }, renderMarkdownNodes(text));
  const more = long ? h('button', { type: 'button', class: 'link more', 'data-action': 'show-more', 'aria-expanded': 'false', onclick: () => {
    const open = body.classList.contains('clamp');
    body.classList.toggle('clamp', !open);
    more.setAttribute('aria-expanded', String(open));
    more.textContent = open ? 'Show less' : 'Show more';
  } }, 'Show more') : null;
  return h('div', { class: `cmt cm${who.cls === 'person' && kind === 'answer' ? ' person' : ''}`, 'data-kind': kind },
    h('span', { class: `av av-${who.cls}`, 'aria-hidden': 'true' }, initials(who.name)),
    h('div', { class: 'cm-main' },
      h('div', { class: 'who' }, h('b', { class: 'cwho' }, who.name), h('span', { class: 'kind' }, kind), h('span', { class: 'when t' }, when ? when(c.createdAt) : '')),
      body, more));
}

/** The Comments section: the thread, then `form` (the add-comment form made by the page). */
export function commentsSection(comments, form, opts = {}) {
  const list = comments || [];
  return h('section', { class: 'task-comments', 'data-part': 'task-comments' },
    h('h3', { class: 'task-sec sec' }, `Comments · ${list.length}`),
    list.length ? h('div', { class: 'cm-thread' }, list.map(c => comment(c, opts))) : null,
    form);
}
