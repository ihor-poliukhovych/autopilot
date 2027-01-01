// Tiny helpers. Text is always set as text, never as HTML.

/** ADR 0250: one rating of a change as text: "high: reason", or "not rated". */
export function ratingText(rating) {
  if (!rating || !rating.level) return 'not rated';
  return rating.reason ? `${rating.level}: ${rating.reason}` : rating.level;
}

/** The win and shipping-risk lines for a task page or an Inbox card; null when the change has no rating at all. */
export function ratingsLine(ratings, part = 'ratings') {
  if (!ratings || (!ratings.win && !ratings.shippingRisk)) return null;
  return h('div', { class: 'muted small', 'data-part': part },
    h('div', { 'data-part': `${part}-win` }, `Win ${ratingText(ratings.win)}`),
    h('div', { 'data-part': `${part}-risk` }, `Shipping risk ${ratingText(ratings.shippingRisk)}`));
}

export function h(tag, attrs, ...children) {
  const el = document.createElement(tag);
  for (const [key, value] of Object.entries(attrs || {})) {
    if (value === undefined || value === null || value === false) continue;
    if (key === 'class') el.className = value;
    else if (key.startsWith('on') && typeof value === 'function') el.addEventListener(key.slice(2), value);
    else if (key === 'style') el.style.cssText = value; // set through the CSSOM: the content policy blocks style attributes
    else if (key === 'value') el.value = value;
    else if (key === 'checked' || key === 'disabled' || key === 'selected' || key === 'open') el[key] = !!value;
    else el.setAttribute(key, value === true ? '' : String(value));
  }
  append(el, children);
  return el;
}

export function append(el, children) {
  for (const child of children.flat(Infinity)) {
    if (child === null || child === undefined || child === false) continue;
    el.append(child instanceof Node ? child : document.createTextNode(String(child)));
  }
  return el;
}

/** Like el.append, but skips null, undefined and false (native append would print "null"). */
export function put(el, ...children) { return append(el, children); }

export function clear(el) { el.replaceChildren(); return el; }

// The Details window of the task panel. The line under the title says the main facts; this window holds the
// rest: the triage reason, state, labels, parent, depends on, created and updated, the branch, budget and agent runs,
// the active time, events, last activity, the models and the history. The Task tab (tasks.js) fills the slots, the panel
// (pipeline.js) draws them on every tab. They live here because pipeline.js and tasks.js both need them.

/** The elements the Task tab fills, kept on its container so that the panel of any tab can show them. */
export function detailSlots(container) {
  if (!container.detailSlots) {
    container.detailSlots = { group: h('span', { class: 'pdl-group', hidden: true }), updated: h('span', { class: 'pdl-updated', hidden: true }), body: h('div', { class: 'details-facts stack', 'data-part': 'details-facts' }) };
  }
  return container.detailSlots;
}

let detailsNow = null; // { id, dialog, link }: the window that is open now, moved to the body while it is open

export const detailsOpenFor = id => !!detailsNow && detailsNow.id === String(id);

/** The panel of this task that is in the page now, or null: the panel may have been drawn again, or show another task. */
function panelOf(id) {
  const panels = globalThis.document && typeof document.querySelectorAll === 'function' ? [...document.querySelectorAll('.pdetail')] : [];
  return panels.find(p => p.getAttribute('data-task') === id) || null;
}

// Back to the list on a phone stops the hashchange before it gets here (listNavigation), so popstate is listened to as well.
const MOVES = ['popstate', 'hashchange'];

/** Closes the open window, for a move to another task or page. */
export function closeDetails() {
  if (detailsNow && detailsNow.dialog.open) detailsNow.dialog.close();
}

const detailsContent = (meta, body) => [meta.length ? h('div', { class: 'meta details-meta', 'data-part': 'details-meta' }, meta) : null, body];

/**
 * The window of a panel that is being drawn: a closed dialog with a title and ✕, then the body (`meta` facts of the panel,
 * then the Task tab's slot). It reuses the modal classes of the pool settings window (.pool-dlg), whose body already
 * scrolls inside the fixed dialog. When the window of this task is open, it stays the one window: it gets the new facts
 * and null is returned. A window open for another task is closed.
 */
export function detailsDialog(id, { meta = [], body = null } = {}) {
  if (detailsOpenFor(id)) {
    // Only what changed is replaced, so the focus and an open History inside the window stay.
    const holder = detailsNow.dialog.detailsBody;
    const [facts, own] = detailsContent(meta, body);
    holder.querySelector('[data-part="details-meta"]')?.remove();
    if (own && own.parentNode !== holder) put(clear(holder), own);
    if (facts) holder.prepend(facts);
    return null;
  }
  closeDetails();
  const titleId = `details-title-${id}`;
  const dialog = h('dialog', { class: 'pool-dlg details-dlg pdetail-meta', 'data-part': 'details-dialog', role: 'dialog', 'aria-modal': 'true', 'aria-labelledby': titleId });
  const close = () => { if (dialog.open) dialog.close(); };
  dialog.detailsBody = h('div', { class: 'pool-dlg-body' }, detailsContent(meta, body));
  dialog.append(
    h('div', { class: 'pool-dlg-head' }, h('h2', { id: titleId }, 'Details'),
      h('button', { type: 'button', class: 'bt i pico', 'data-part': 'close-details', 'aria-label': 'Close', title: 'Close', onclick: close }, '✕')),
    dialog.detailsBody);
  // Escape makes the browser close a modal dialog itself; a click on the backdrop is a click on the dialog element.
  dialog.addEventListener('click', ev => { if (ev.target === dialog) close(); });
  dialog.addEventListener('close', () => {
    const state = detailsNow;
    if (!state || state.dialog !== dialog) return;
    detailsNow = null;
    for (const move of MOVES) globalThis.removeEventListener?.(move, closeDetails);
    dialog.remove?.();
    // Back into the panel of this task, so its link opens the window again. When the page shows something else, it is dropped.
    const panel = panelOf(state.id);
    if (!panel) {
      const next = state.link.isConnected !== false ? state.link : document.querySelector('.pdetail [data-part="open-details"]');
      next?.focus?.();
      return;
    }
    panel.append(dialog);
    panel.querySelector('[data-part="open-details"]')?.focus();
  });
  return dialog;
}

/** Opens the window over the page. It moves to the body, so a redraw of the panel does not close it; a move to another address does. */
export function openDetails(id, dialog, link) {
  if (dialog.open) return;
  detailsNow = { id: String(id), dialog, link };
  if (globalThis.document && document.body) document.body.append(dialog);
  for (const move of MOVES) globalThis.addEventListener?.(move, closeDetails);
  dialog.showModal();
  dialog.querySelector?.('[data-part="close-details"]')?.focus?.();
}

const CODE = /`[^`]+`|[\w.-]+(?:[\\/][\w.-]+)+|\b[\w-]+\.(?:cs|csproj|slnx|js|mjs|json|md|css|html|ts|txt)\b/g;
/** Text as nodes, with `code` (backticks removed) and file names in <code> (monospace). */
export function mono(text) {
  text = String(text);
  const out = [];
  let last = 0;
  for (const m of text.matchAll(CODE)) {
    if (m.index > last) out.push(text.slice(last, m.index));
    out.push(h('code', {}, m[0].replace(/^`|`$/g, '')));
    last = m.index + m[0].length;
  }
  if (last < text.length) out.push(text.slice(last));
  return out;
}

export function toast(message, bad = false) {
  const box = document.getElementById('toasts');
  const item = h('div', { class: 'toast' + (bad ? ' bad' : '') }, message);
  box.append(item);
  setTimeout(() => item.remove(), bad ? 8000 : 3500);
}

/**
 * A toast with one Undo button. Call it only after the action's request has succeeded; a failed action keeps
 * the red `toast(e.message, true)`. `undo` is an async function that sends the way-back request; while it runs the button
 * is disabled and reads "Undoing…", and a second press does nothing. On success the toast becomes a plain toast with
 * `done` and `after()` (the view's reload) runs; on failure a red "Could not undo: <message>" shows. The toast removes
 * itself after `ms`; hover or focus inside it holds that timer, and Esc dismisses it. It never takes focus.
 */
export function undoToast(message, undo, { ms = 10000, done = 'Undone.', after } = {}) {
  const box = document.getElementById('toasts');
  let started = false;
  let timer = null;
  let left = ms;
  let since = 0;
  const holds = new Set();
  const clearTimer = () => { if (timer !== null) { clearTimeout(timer); timer = null; } };
  const dismiss = () => { clearTimer(); item.remove(); };
  const run = () => {
    if (timer !== null || started || holds.size) return;
    since = Date.now();
    timer = setTimeout(dismiss, Math.max(left, 0));
  };
  const hold = (why, on) => {
    if (started) return;
    if (on) { if (timer !== null) left -= Date.now() - since; clearTimer(); holds.add(why); } else { holds.delete(why); run(); }
  };
  const button = h('button', { type: 'button', class: 'bt g', 'data-action': 'undo', onclick: async () => {
    if (started) return;
    started = true; clearTimer();
    button.disabled = true;
    button.textContent = 'Undoing…';
    try { await undo(); } catch (e) { dismiss(); toast(`Could not undo: ${e.message}`, true); return; }
    dismiss();
    toast(done);
    if (after) { try { await after(); } catch { /* the undo itself worked; the next refresh shows the state */ } }
  } }, 'Undo');
  const item = h('div', { class: 'toast undo', 'data-part': 'undo-toast',
    onmouseenter: () => hold('hover', true), onmouseleave: () => hold('hover', false),
    onfocusin: () => hold('focus', true), onfocusout: () => hold('focus', false),
    onkeydown: ev => { if (ev.key === 'Escape' && !started) dismiss(); } },
  h('span', { class: 'toast-msg' }, message), button);
  box.append(item);
  run();
  return item;
}

export function ask({ title, body, confirm = 'Confirm', danger = false, cancel = 'Cancel' }) {
  const dialog = document.getElementById('dialog');
  return new Promise(resolve => {
    const done = value => { dialog.close(); resolve(value); };
    clear(dialog);
    const no = h('button', { type: 'button', onclick: () => done(false) }, cancel);
    const yes = h('button', { type: 'button', class: danger ? 'danger' : 'primary', onclick: () => done(true) }, confirm);
    dialog.append(h('h2', {}, title), h('div', { class: 'stack' }, body), h('div', { class: 'row end' }, no, yes));
    dialog.addEventListener('cancel', () => resolve(false), { once: true });
    dialog.onkeydown = ev => trapTab(dialog, ev);
    dialog.showModal();
    // The focus starts on the default button, not on the first field of the body (an optional field looked required).
    // A danger dialog starts on Cancel, so Enter never deletes by accident.
    (danger ? no : yes).focus();
  });
}

/** Keeps Tab and Shift+Tab inside the dialog: from the last control back to the first, and the other way round. */
function trapTab(dialog, ev) {
  if (ev.key !== 'Tab') return;
  const items = [...dialog.querySelectorAll('button, a[href], input, select, textarea, [tabindex]:not([tabindex="-1"])')].filter(el => !el.disabled && !el.hidden);
  if (!items.length) return;
  const first = items[0];
  const last = items[items.length - 1];
  if (ev.shiftKey && (document.activeElement === first || !dialog.contains(document.activeElement))) { ev.preventDefault(); last.focus(); }
  else if (!ev.shiftKey && document.activeElement === last) { ev.preventDefault(); first.focus(); }
}

export function ago(iso) {
  if (!iso) return '';
  const seconds = Math.round((Date.now() - new Date(iso).getTime()) / 1000);
  if (seconds < 60) return 'just now';
  for (const [size, name] of [[86400, 'd'], [3600, 'h'], [60, 'min']]) {
    if (seconds >= size) return `${Math.floor(seconds / size)} ${name} ago`;
  }
  return '';
}

export function badge(text, kind = '') { return h('span', { class: 'badge ' + kind }, text); }

export function field(label, input, hint) {
  return h('label', { class: 'field' }, h('span', { class: 'lbl' }, label), input, hint ? h('p', { class: 'hint' }, hint) : null);
}

/** A newcomer-friendly empty state. `action` is { label, href } or { label, onclick }: the next step as a button. */
export function emptyState(text, action, title, { icon = true } = {}) {
  const button = action && (action.href
    ? h('a', { class: 'btn primary', href: action.href }, action.label)
    : h('button', { type: 'button', class: 'primary', onclick: action.onclick }, action.label));
  // icon: false drops the "+" circle, which looks like a button but does nothing.
  return h('div', { class: 'empty' }, icon ? h('div', { class: 'icon', 'aria-hidden': 'true' }, '+') : null, title ? h('h2', {}, title) : null, h('p', {}, text), button);
}

/** A small stroke icon (one SVG path, currentColor), hidden from screen readers. Without SVG support (tests): a plain span. */
export function svgIcon(d, size = 16, box = 12) {
  if (typeof document.createElementNS !== 'function') return h('span', { class: 'icon', 'aria-hidden': 'true' });
  const ns = 'http://www.w3.org/2000/svg';
  const svg = document.createElementNS(ns, 'svg');
  for (const [k, v] of Object.entries({ width: size, height: size, viewBox: `0 0 ${box} ${box}`, 'aria-hidden': 'true' })) svg.setAttribute(k, String(v));
  const path = document.createElementNS(ns, 'path');
  for (const [k, v] of Object.entries({ d, fill: 'none', stroke: 'currentColor', 'stroke-width': '1.5' })) path.setAttribute(k, v);
  svg.append(path);
  return svg;
}

const pad2 = n => String(n).padStart(2, '0');
export function clock(date = new Date()) { return `${pad2(date.getHours())}:${pad2(date.getMinutes())}:${pad2(date.getSeconds())}`; }

/**
 * The reusable stats strip: counts on the left, "updated HH:MM:SS every 10 s" and a Refresh button on the right.
 * `counts` is a list of [label, value]; `onRefresh` may return new counts. Returns the element with
 * `update(counts)` to redraw the counts and `stop()` to end the 10 s timer.
 */
/**
 * The live indicator (D-047), one component for every page that reads its data again by itself: "Updated hh:mm:ss ·
 * every N s", a dot that beats on each read (red when it failed), a bar that fills toward the next read and a refresh
 * icon that spins while it loads. start() reads every N s while the tab is visible; stop() ends that. beat(ok) marks a
 * read; a failed read says "Not updated since hh:mm:ss". Styled by the shared base (D-050); pages only use these calls.
 */
export function liveIndicator({ every = 10, onRefresh, giveUpAfter = 60 } = {}) {
  const stamp = h('b', { class: 'live-time' }, 'never');
  const button = h('button', { type: 'button', class: 'refresh', title: 'Read again now' },
    svgIcon('M10 6a4 4 0 1 1-1.2-2.8M10 1.5V4H7.5', 12), h('span', { class: 'sr-only' }, 'Refresh'));
  const label = h('span', { class: 'live-label' }, 'Updated ');
  const everyText = h('span', { class: 'every' }, ` · every ${every} s `);
  const el = h('span', { class: 'live', 'data-part': 'live', 'data-state': 'wait', role: 'status' },
    h('span', { class: 'live-dot', 'aria-hidden': 'true' }), h('span', {}, label, stamp), everyText,
    button, h('span', { class: 'tick', 'aria-hidden': 'true' }));
  // In the header box "every N s" is the tooltip, and the bar fills in the time of this page's interval.
  el.title = `Updated every ${every} s`;
  if (el.style && typeof el.style.setProperty === 'function') el.style.setProperty('--live-every', `${every}s`);
  let busy = null;
  let timer = null;
  const run = () => {
    if (busy) return busy;
    button.disabled = true;
    button.classList.toggle('loading', true);
    busy = (async () => {
      // A request that never answers would hold `busy` for good and stop the page: give it up, so the next tick reads again.
      let limit = null;
      const gaveUp = new Promise((_, reject) => {
        limit = setTimeout(() => { el.beat(false); reject(new Error('No answer from Autopilot. Trying again.')); }, giveUpAfter * 1000);
        if (limit && typeof limit.unref === 'function') limit.unref();
      });
      try { await Promise.race([onRefresh ? onRefresh() : null, gaveUp]); } finally { clearTimeout(limit); button.disabled = false; button.classList.toggle('loading', false); busy = null; }
    })();
    return busy;
  };
  button.addEventListener('click', () => run().catch(e => toast(e.message, true)));
  el.beat = (ok, at = new Date()) => {
    el.setAttribute('data-state', ok ? 'ok' : 'error');
    if (ok) stamp.textContent = clock(at);
    el.title = ok ? `Updated ${stamp.textContent} · every ${every} s` : `Not updated since ${stamp.textContent}`;
    label.textContent = ok ? 'Updated ' : 'Not updated since ';
    everyText.hidden = !ok;
    el.classList.toggle('beat', false);
    void el.offsetWidth; // restart the beat and the tick bar
    el.classList.toggle('beat', true);
  };
  el.refresh = run;
  el.start = () => {
    if (timer) return;
    // A failed background read is ignored: the next tick reads again, and the caller's own refresh shows errors.
    timer = setInterval(() => (globalThis.document && document.hidden ? undefined : run().catch(() => {})), every * 1000);
    if (timer && typeof timer.unref === 'function') timer.unref();
  };
  el.stop = () => { if (timer) clearInterval(timer); timer = null; if (mounted === el) { mounted = null; const slot = globalThis.document && document.getElementById(LIVE_SLOT); if (slot) { slot.replaceChildren();} } };
  return el;
}

// The one place the live indicator lives, in the header between the pool state and the Autopilot switch.
// A page mounts its indicator here (one at a time); the router clears the slot and stops the old one on every page change.
const LIVE_SLOT = 'header-live';
let mounted = null;
export function mountLive(el) {
  const slot = globalThis.document && document.getElementById(LIVE_SLOT);
  if (!slot) return el;
  if (mounted && mounted !== el && typeof mounted.stop === 'function') mounted.stop();
  mounted = el;
  slot.replaceChildren(el);
  slot.hidden = false;
  return el;
}
export const hasLive = () => !!mounted;
export function clearLive() {
  const slot = globalThis.document && document.getElementById(LIVE_SLOT);
  if (mounted && typeof mounted.stop === 'function') mounted.stop();
  mounted = null;
  if (!slot) return;
  // The slot stays in the header with the width of the refresh icon, so the buttons after it do not move while a page loads.
  slot.replaceChildren();
}

export function statsStrip({ counts = [], onRefresh, every = 10000 } = {}) {
  const left = h('div', { class: 'stats-counts' });
  const el = h('div', { class: 'stats-strip', role: 'group', 'aria-label': 'Counts' });
  const draw = list => { left.replaceChildren(); for (const [label, value] of list) left.append(h('span', { class: 'stat' }, h('b', {}, String(value)), ' ' + label)); };
  const live = liveIndicator({ every: Math.round(every / 1000), onRefresh: async () => {
    try { const next = onRefresh ? await onRefresh() : null; if (Array.isArray(next)) draw(next); live.beat(true); }
    catch (e) { live.beat(false); throw e; }
  } });
  draw(counts); live.beat(true);
  el.append(left, h('div', { class: 'stats-right' }, live));
  if (every > 0) live.start();
  el.update = draw;
  el.stop = () => live.stop();
  return el;
}

export function loading(text = 'Loading…') {
  return h('div', { class: 'loading', role: 'status' }, h('span', { class: 'spinner', 'aria-hidden': 'true' }), text);
}

export async function busy(button, work) {
  button.disabled = true;
  try { return await work(); } finally { button.disabled = false; }
}

// The detail panel sticks while a long list scrolls, but only when it fits the viewport; otherwise it scrolls with the page.
export function keepStickyFit(el) {
  const fit = () => el.classList.toggle('is-sticky', el.offsetHeight + 32 <= window.innerHeight);
  if (!el.isConnected) return;
  if (!el._stickyWatch && typeof ResizeObserver === 'function') { el._stickyWatch = new ResizeObserver(fit); el._stickyWatch.observe(el); }
  fit();
}

const handled = new WeakSet();

/** A page handled this hash change itself: the router does not run for it, in whatever order the handlers run. */
export function stopRoute(ev) {
  if (!ev) return;
  handled.add(ev);
  ev.stopImmediatePropagation?.();
}

/**
 * Calls the app router on a hash change after every other handler, and not at all after `stopRoute`. Browsers differ in
 * the order of handlers on the window itself and in what the event's own flags say later, so neither is relied on.
 */
export function routeLast(route, win = globalThis) {
  win.addEventListener('hashchange', ev => setTimeout(() => { if (!handled.has(ev)) route(); }, 0));
}
