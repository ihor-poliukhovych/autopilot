// The rules of Autopilot mode that need no page: which badges show.
// No DOM here, so the rules can be tested on their own.

export const SWITCH_LABEL = 'Autopilot mode: let the agent answer questions for you';
export const BADGE_TEXT = 'Autopilot mode';

/** Which Autopilot mode parts are visible for a mode: both badges and the Back to normal button follow it. */
export const visibleParts = on => ({ topBadge: !!on, backToNormal: !!on });

let afterSwitchOn = null;

/** The hook for the warp animation: it is called once after a confirmed switch-on (not for a switch-off). */
export function onSwitchedOn(fn) { afterSwitchOn = typeof fn === 'function' ? fn : null; }
export function switchedOn() { if (afterSwitchOn) afterSwitchOn(); }
