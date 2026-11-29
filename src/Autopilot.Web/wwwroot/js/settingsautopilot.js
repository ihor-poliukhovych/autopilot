import { get, put } from './api.js';
import { h, clear, toast, badge } from './dom.js';
import { CONFIRM_WORD, HOLD_MS, SWITCH_LABEL, BADGE_TEXT, typedConfirms, createHold, visibleParts, switchedOn, onSwitchedOn } from './settingsautopilotrule.js';
import { warp } from './warp.js';

// Autopilot mode in the page: the switch (Pool page and Settings), the confirmation, both badges and Back to normal.
const url = key => `/projects/${encodeURIComponent(key)}/pool/autopilot-mode`;

onSwitchedOn(() => { try { warp(); } catch { /* the animation is decoration; the mode is already on */ } });

// Everything that shows the mode listens here, so one change updates the switch and both badges.
const listeners = new Set();
let current = { enabled: false, stayHuman: ['secrets', 'paid'] };
function publish(view) {
  current = { enabled: !!view.enabled, stayHuman: view.stayHuman || current.stayHuman };
  for (const fn of [...listeners]) {
    // An element that was on the page and was removed (the page was redrawn) stops listening.
    if (fn.el.isConnected) fn.attached = true;
    if (fn.attached && !fn.el.isConnected) listeners.delete(fn); else fn(current.enabled);
  }
}
function follow(el, fn) { fn.el = el; listeners.add(fn); fn(current.enabled); }

async function save(key, enabled) {
  const view = await put(url(key), { enabled });
  publish(view);
  return view.enabled;
}

/** Back to normal: off at once, no confirmation. */
export async function backToNormal(key) {
  try { await save(key, false); toast('Back to normal. Questions for you wait for you again.'); }
  catch (e) { toast(e.message, true); }
}

const STAY_LABELS = { secrets: 'Secrets, passwords and keys', paid: 'Anything that costs money' };

/** The confirmation. Resolves true only after AUTOPILOT was typed exactly or the button was held for two seconds. */
export function confirmAutopilot(stayHuman = current.stayHuman) {
  const dialog = document.getElementById('dialog');
  return new Promise(resolve => {
    let settled = false;
    const done = value => { if (settled) return; settled = true; hold.release(); dialog.close(); resolve(value); };
    const hold = createHold(() => done(true));
    const typed = h('input', { type: 'text', id: 'autopilot-confirm-text', autocomplete: 'off', spellcheck: 'false', 'aria-describedby': 'autopilot-confirm-hint' });
    const enable = h('button', { type: 'button', class: 'primary', disabled: true }, 'Turn on Autopilot mode');
    typed.addEventListener('input', () => { enable.disabled = !typedConfirms(typed.value); });
    typed.addEventListener('keydown', ev => { if (ev.key === 'Enter' && typedConfirms(typed.value)) done(true); });
    enable.addEventListener('click', () => { if (typedConfirms(typed.value)) done(true); });
    const holdBtn = h('button', { type: 'button', class: 'autopilot-hold' }, `Hold ${HOLD_MS / 1000} seconds to turn on`);
    const press = () => { holdBtn.classList.add('holding'); hold.press(); };
    const release = () => { holdBtn.classList.remove('holding'); hold.release(); };
    holdBtn.addEventListener('pointerdown', press);
    for (const ev of ['pointerup', 'pointerleave', 'pointercancel', 'blur']) holdBtn.addEventListener(ev, release);
    holdBtn.addEventListener('keydown', ev => { if ((ev.key === ' ' || ev.key === 'Enter') && !ev.repeat) { ev.preventDefault(); press(); } });
    holdBtn.addEventListener('keyup', ev => { if (ev.key === ' ' || ev.key === 'Enter') release(); });
    const stays = [...stayHuman.map(c => STAY_LABELS[c] || c), 'Merging into main: a person reviews and merges every result'];
    clear(dialog);
    dialog.append(
      h('h2', {}, 'Turn on Autopilot mode?'),
      h('div', { class: 'stack autopilot-confirm' },
        h('p', {}, 'The pool master will answer the questions that now wait for you, so tasks keep moving while you are away.'),
        h('div', {}, h('b', {}, 'What the agent decides'),
          h('ul', {}, ['Which option to take when a task asks a question', 'Settings, stored data, contracts, rules and similar choices that normally wait for you'].map(t => h('li', {}, t)))),
        h('div', {}, h('b', {}, 'What stays with a person'), h('ul', {}, stays.map(t => h('li', {}, t)))),
        h('p', {}, h('b', {}, 'Every answer can be undone. '), 'Each one is listed on the Pool page under "Answered in Autopilot mode" with an Undo button.'),
        h('label', { class: 'field' }, h('span', { class: 'lbl' }, `Type ${CONFIRM_WORD} to confirm`), typed),
        h('p', { class: 'hint', id: 'autopilot-confirm-hint' }, `Or hold the button for ${HOLD_MS / 1000} seconds.`),
        holdBtn),
      h('div', { class: 'row end' }, h('button', { type: 'button', onclick: () => done(false) }, 'Cancel'), enable));
    dialog.addEventListener('cancel', () => { if (!settled) { settled = true; hold.release(); resolve(false); } }, { once: true });
    dialog.showModal();
    typed.focus();
  });
}

/** Turns the mode on after the confirmation. Leaves it off (and returns false) on a cancel, wrong text or early release. */
export async function enableWithConfirmation(key) {
  if (!await confirmAutopilot()) return false;
  try { await save(key, true); } catch (e) { toast(e.message, true); return false; }
  switchedOn(); // starts the warp
  return true;
}

/** The switch. It shows the saved mode; turning it on asks first, turning it off does not. */
export function autopilotSwitch(key) {
  const box = h('input', { id: 'set-autopilot-mode', type: 'checkbox', role: 'switch', class: 'pool-switch autopilot-switch', 'aria-describedby': 'set-autopilot-mode-hint' });
  box.addEventListener('change', async () => {
    const wantOn = box.checked;
    box.checked = !wantOn; // the saved mode decides what shows, not the click
    if (wantOn) await enableWithConfirmation(key);
    else await backToNormal(key);
  });
  const row = h('div', { class: 'pool-set autopilot-set', 'data-part': 'autopilot-switch' },
    h('div', { class: 'what' }, h('label', { for: 'set-autopilot-mode', id: 'set-autopilot-mode-label' }, SWITCH_LABEL),
      h('p', { class: 'hint', id: 'set-autopilot-mode-hint' }, 'Secrets and paid things still wait for you. Every answer can be undone.')),
    h('div', { class: 'control' }, h('span', { class: 'pool-switch-hit' }, box)));
  follow(row, on => { box.checked = on; });
  get(url(key)).then(publish).catch(e => toast(e.message, true));
  return row;
}

/** The badge of the Pool page, with the Back to normal button. Hidden while the mode is off. */
export function poolBanner(key) {
  const el = h('div', { class: 'autopilot-banner', 'data-part': 'autopilot-pool-badge', role: 'status' },
    badge(BADGE_TEXT, 'info'),
    h('span', { class: 'small' }, 'The agent answers questions for you.'),
    h('button', { type: 'button', class: 'sm', onclick: () => backToNormal(key) }, 'Back to normal'));
  follow(el, on => { el.hidden = !visibleParts(on).poolBadge; });
  return el;
}

/** The badge in the top bar. */
export function topBadge() {
  const el = document.getElementById('autopilot-badge');
  if (el) follow(el, on => { el.hidden = !visibleParts(on).topBadge; });
  return el;
}

/** Reads the saved mode for a project (or hides the badge when no project is open). */
export async function refreshTopBadge(key) {
  if (!key) { publish({ enabled: false }); return; }
  try { publish(await get(url(key))); } catch { publish({ enabled: false }); }
}
