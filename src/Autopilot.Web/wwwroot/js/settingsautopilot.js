import { get, put } from './api.js';
import { h, clear, toast, badge } from './dom.js';
import { CONFIRM_WORD, HOLD_MS, SWITCH_LABEL, BADGE_TEXT, typedConfirms, createHold, visibleParts, switchedOn, onSwitchedOn } from './settingsautopilotrule.js';
import { warp } from './warp.js';

// Autopilot mode in the page: one switch for the whole workspace in the site header, the confirmation, and the
// state with Back to normal on the Pool page.
const URL = '/autopilot-mode';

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

async function save(enabled) {
  const view = await put(URL, { enabled });
  publish(view);
  return view.enabled;
}

/** Back to normal: off at once, no confirmation. */
export async function backToNormal() {
  try { await save(false); toast('Back to normal. Questions for you wait for you again, in every project.'); }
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
        h('p', {}, 'In every project, the pool master will answer the questions that now wait for you, so tasks keep moving while you are away.'),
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
export async function enableWithConfirmation() {
  if (!await confirmAutopilot()) return false;
  try { await save(true); } catch (e) { toast(e.message, true); return false; }
  switchedOn(); // starts the warp
  return true;
}

/** The switch in the site header. Off: asks first, then turns the mode on. On: Back to normal at once. */
export function headerSwitch() {
  const btn = document.getElementById('autopilot-toggle');
  if (!btn) return null;
  btn.addEventListener('click', async () => {
    if (btn.disabled) return;
    btn.disabled = true;
    try { if (current.enabled) await backToNormal(); else await enableWithConfirmation(); }
    finally { btn.disabled = false; }
  });
  follow(btn, on => {
    btn.setAttribute('aria-checked', on ? 'true' : 'false');
    btn.title = on
      ? 'Autopilot mode is on: the agent answers questions for you in every project. Click for Back to normal.'
      : `${SWITCH_LABEL} (every project)`;
  });
  return btn;
}

/** The state on the Pool page: the badge with Back to normal while on, one quiet line while off. */
export function poolBanner() {
  const on = h('div', { class: 'autopilot-banner', 'data-part': 'autopilot-pool-badge', role: 'status' },
    badge(BADGE_TEXT, 'info'),
    h('span', { class: 'small' }, 'The agent answers questions for you, in every project.'),
    h('button', { type: 'button', class: 'sm', onclick: () => backToNormal() }, 'Back to normal'));
  const off = h('p', { class: 'hint autopilot-off', 'data-part': 'autopilot-pool-off' }, 'Autopilot mode is off. Questions wait for you; switch it on in the header.');
  const box = h('div', {}, on, off);
  follow(box, isOn => { const v = visibleParts(isOn); on.hidden = !v.poolBadge; off.hidden = v.poolBadge; });
  return box;
}

/** Reads the saved mode of the workspace; every part that shows it follows. */
export async function refreshMode() {
  try { publish(await get(URL)); } catch { /* keep what is shown */ }
}
