// The Pool page's "Run pool" button. Pure, so Node tests can check it.
// When the pool is empty the button is disabled and a visible hint next to it explains why; the hint is linked with
// aria-describedby, and the button carries no title or aria-label, so its accessible name stays its visible text.

export const RUN_POOL_LABEL = 'Run pool';
export const EMPTY_POOL_HINT = 'Add tasks to the pool first.';
export const EMPTY_POOL_HINT_ID = 'pool-run-hint';

export const RESUME_AND_RUN_LABEL = 'Resume and run';
export const PERSON_PAUSE_REASON = 'Paused by a person';

/**
 * A pause a person asked for: "Pause pool" ("Paused by a person") and "Pause now" ("Paused by a person, running tasks
 * stopped") alike (#858: matching only the first left "Run pool" after "Pause now", and the server refused it).
 */
export const isPersonPause = pause => !!pause && !pause.retryAt
  && (pause.stopsRunning === true || String(pause.reason ?? '').startsWith(PERSON_PAUSE_REASON));

const hhmm = d => `${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`;

/**
 * Attributes for the button, its label, whether it lifts a person pause first (resume), and the hint text (null when
 * nothing needs saying). D-049: a person pause turns the button into "Resume and run"; a timed pause (a usage limit)
 * disables it until its time and says why; an empty pool disables it as before.
 */
export function runPoolButton(count, pause = null, now = new Date()) {
  const empty = !count;
  const person = isPersonPause(pause);
  const until = pause && pause.retryAt ? new Date(pause.retryAt) : null;
  const waiting = !!until && until > now;
  const hint = empty ? { id: EMPTY_POOL_HINT_ID, text: EMPTY_POOL_HINT }
    : waiting ? { id: EMPTY_POOL_HINT_ID, text: `Paused until ${hhmm(until)}: ${pause.reason}` }
      : null;
  return {
    attrs: { type: 'button', class: 'bt p', disabled: empty || waiting, 'aria-describedby': hint ? EMPTY_POOL_HINT_ID : null },
    label: person && !empty ? RESUME_AND_RUN_LABEL : RUN_POOL_LABEL,
    resume: person && !empty,
    hint,
  };
}
