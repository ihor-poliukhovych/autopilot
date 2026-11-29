// The Pool page's "Run pool" button. Pure, so Node tests can check it.
// When the pool is empty the button is disabled and a visible hint next to it explains why; the hint is linked with
// aria-describedby, and the button carries no title or aria-label, so its accessible name stays its visible text.

export const RUN_POOL_LABEL = 'Run pool';
export const EMPTY_POOL_HINT = 'Add tasks to the pool first.';
export const EMPTY_POOL_HINT_ID = 'pool-run-hint';

/** Attributes for the button and the hint text (null when the pool has tasks). */
export function runPoolButton(count) {
  const empty = !count;
  return {
    attrs: { type: 'button', class: 'primary', disabled: empty, 'aria-describedby': empty ? EMPTY_POOL_HINT_ID : null },
    label: RUN_POOL_LABEL,
    hint: empty ? { id: EMPTY_POOL_HINT_ID, text: EMPTY_POOL_HINT } : null,
  };
}
