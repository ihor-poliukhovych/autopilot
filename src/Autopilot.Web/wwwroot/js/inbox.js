import { get, post } from './api.js';
import { h, clear, toast, badge, emptyState, ago, keepStickyFit } from './dom.js';
import * as needs from './needs.js';
import { signInButton } from './claudeaccount.js';

const base = key => `/projects/${encodeURIComponent(key)}`;

/** Keeps the count badge on the Inbox tab equal to the list; no badge when nothing waits. */
function setBadge(key, count) {
  const link = document.querySelector(`#tabs a[href="#/p/${encodeURIComponent(key)}/inbox"]`);
  if (!link) return;
  link.querySelector('.count')?.remove();
  if (count > 0) link.append(h('span', { class: 'count' }, String(count)));
}

// Everything that waits for a person, oldest first: needs-human questions and parked tasks.
export async function render({ view, key }) {
  let items = await get(`${base(key)}/inbox`);
  let selected = null;
  let stopNeeds = null;
  const list = h('div', { class: 'stack', 'data-part': 'inbox-list' });
  const detail = h('div', { class: 'stack', 'data-part': 'inbox-detail' });
  const same = (a, b) => a && b && a.kind === b.kind && a.id === b.id;

  async function reload() {
    items = await get(`${base(key)}/inbox`);
    if (selected && !items.some(i => same(i, selected))) selected = null;
    if (!selected && items.length) selected = items[0];
    paintList();
    paintDetail();
  }

  function paintList() {
    setBadge(key, items.length);
    clear(list);
    if (!items.length) {
      list.append(emptyState('Questions for you and tasks the pool parked show up here.', null, 'Nothing waits for you'));
      return;
    }
    for (const item of items) {
      list.append(h('button', {
        type: 'button', class: 'card inbox-card' + (same(item, selected) ? ' selected' : ''), 'data-kind': item.kind, 'data-id': item.id,
        'aria-current': same(item, selected) ? 'true' : null,
        onclick: () => { selected = item; paintList(); paintDetail(); },
      },
      h('div', { class: 'inbox-head' },
        item.kind === 'paused' ? null : h('span', { class: 'inbox-id' }, `#${item.id}`),
        item.kind === 'paused' ? badge('paused', 'bad') : item.kind === 'parked' ? badge('parked', 'warn') : badge('question', 'info'),
        item.kind === 'question' && item.parkReason ? badge('parked', 'warn') : null,
        h('span', { class: 'inbox-age muted small' }, ago(item.createdAt))),
      h('div', { class: 'inbox-title' }, item.title),
      h('p', { class: 'inbox-summary muted small' }, item.kind === 'question' ? (item.question?.question || '') : (item.parkReason || '')),
      item.kind === 'question' && item.parkReason ? h('p', { class: 'inbox-summary muted small' }, `Parked: ${item.parkReason}`) : null));
    }
  }

  async function paintDetail() {
    requestAnimationFrame(() => keepStickyFit(detail));
    if (stopNeeds) { stopNeeds(); stopNeeds = null; }
    clear(detail);
    if (!selected) return;
    if (selected.kind === 'paused') {
      // One item for the whole pause: the tasks stay queued and start again after it.
      const pause = selected.pause || {};
      detail.append(h('section', { class: 'card stack', 'data-part': 'inbox-paused' },
        h('div', { class: 'row between' }, h('h2', {}, selected.title), badge('paused', 'bad')),
        h('p', { class: 'prewrap' }, selected.parkReason),
        pause.retryAt ? h('p', {}, `It starts again by itself after ${new Date(pause.retryAt).toLocaleString()}. The tasks stay in the queue.`) : null,
        h('div', { class: 'row' },
          h('button', { type: 'button', class: 'primary', onclick: async () => {
            try { await post(`${base(key)}/pool/resume`); await reload(); } catch (e) { toast(e.message, true); }
          } }, 'Resume now'),
          pause.accountProblem ? signInButton() : null,
          h('a', { class: 'btn', href: `#/p/${encodeURIComponent(key)}/pool` }, 'Open pool'))));
      return;
    }
    if (selected.kind === 'parked') {
      const item = selected;
      detail.append(h('section', { class: 'card stack' },
        h('div', { class: 'row between' }, h('h2', {}, `#${item.id} ${item.title}`), badge('parked', 'warn')),
        h('p', { class: 'prewrap' }, item.parkReason),
        h('div', { class: 'row' },
          h('button', { type: 'button', class: 'primary', onclick: async () => {
            try { await post(`${base(key)}/pool/parked/${encodeURIComponent(item.id)}/unpark`); await reload(); } catch (e) { toast(e.message, true); }
          } }, 'Unpark'),
          h('a', { class: 'btn', href: `#/p/${encodeURIComponent(key)}/tasks/${encodeURIComponent(item.id)}` }, 'Open task'))));
      return;
    }
    // A question: the needs-a-person card with its option buttons, free-text field and Save and continue.
    if (selected.parkReason) {
      detail.append(h('section', { class: 'card stack', 'data-part': 'inbox-parked-note' },
        h('div', { class: 'row between' }, h('strong', {}, 'This task is also parked'), badge('parked', 'warn')),
        h('p', { class: 'prewrap' }, selected.parkReason)));
    }
    const holder = h('div');
    detail.append(holder);
    const id = selected.id;
    stopNeeds = await needs.render({ view: holder, key, only: id, onChange: current => { if (!current.length) reload().catch(() => {}); } });
  }

  if (items.length) selected = items[0];
  paintList();
  view.append(h('div', { class: 'app-layout', 'data-page': 'inbox' }, h('div', { class: 'app-left' }, list), h('div', { class: 'app-right open' }, detail)));
  paintDetail();
  return () => { if (stopNeeds) stopNeeds(); };
}
