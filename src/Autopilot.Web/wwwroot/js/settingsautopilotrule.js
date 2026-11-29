// The rules of Autopilot mode that need no page: when the confirmation may enable the mode, and which badges show.
// No DOM here, so the rules can be tested on their own.

export const CONFIRM_WORD = 'AUTOPILOT';
export const HOLD_MS = 2000;
export const SWITCH_LABEL = 'Autopilot mode: let the agent answer questions for you';
export const BADGE_TEXT = 'Autopilot mode';

/** The typed text counts only when it is exactly AUTOPILOT (no trimming, no other case). */
export const typedConfirms = text => text === CONFIRM_WORD;

/**
 * The hold-to-confirm button. press() starts the timer, release() before it ends cancels it, and only a hold that
 * lasts the full time calls onConfirm (once). The timer functions can be replaced to test it.
 */
export function createHold(onConfirm, { ms = HOLD_MS, setTimer = setTimeout, clearTimer = clearTimeout } = {}) {
  let timer = null;
  return {
    press() { if (timer === null) timer = setTimer(() => { timer = null; onConfirm(); }, ms); },
    release() { if (timer !== null) { clearTimer(timer); timer = null; } },
    get holding() { return timer !== null; },
  };
}

/** Which Autopilot mode parts are visible for a mode: both badges and the Back to normal button follow it. */
export const visibleParts = on => ({ topBadge: !!on, poolBadge: !!on, backToNormal: !!on });

let afterSwitchOn = null;

/** The hook for the warp animation: it is called once after a confirmed switch-on (not for a switch-off). */
export function onSwitchedOn(fn) { afterSwitchOn = typeof fn === 'function' ? fn : null; }
export function switchedOn() { if (afterSwitchOn) afterSwitchOn(); }
