// The choice 'Add without a passing build and test' (task 644). It is offered under a failed check result, off by default.
// A project added this way gets a warning on its Pool page and the first task 'Set up build and test'; the pool starts
// no other task of it until that task is merged or the warning is turned off. The server decides; this only asks.
import { h } from './dom.js';

// What the failed checks may be for the choice to apply: the build and the tests, and what an empty repository lacks
// (no commit to read, no commands, no paths yet). Anything else (folder, git, identity, task source) still blocks.
const OPEN = new Set(['build command', 'test command', 'config', 'base branch', 'writable paths', 'work items', 'gate limits']);

/** True when every failed check is one the choice covers, and at least one is a build, test or empty-repository check. */
export function covers(result) {
  const failed = (result?.checks || []).filter(c => c.status === 'fail').map(c => c.name);
  return failed.length > 0 && failed.every(name => OPEN.has(name));
}

export function stackText(analysis) {
  const kinds = (analysis?.stacks || []).map(s => s.kind);
  return kinds.length ? `Detected stack: ${[...new Set(kinds)].join(', ')}.` : 'No stack was detected yet.';
}

/**
 * The choice block. `onChange(on)` runs when the box is ticked or cleared. The block is hidden until `show(true)`.
 * `checked()` tells whether it is ticked.
 */
export function noBuildChoice(draft, analysis, { onChange = () => {} } = {}) {
  const box = h('input', { type: 'checkbox', 'data-part': 'no-build-choice' });
  const block = h('div', { class: 'banner warn', 'data-part': 'no-build', hidden: true, role: 'group', 'aria-label': 'Add without a passing build and test' },
    h('label', { class: 'row' }, box, h('b', {}, 'Add without a passing build and test')),
    h('p', {}, 'The project is added with a warning on its Pool page and a first task "Set up build and test". The pool starts no other task of this project until that task is merged or you turn the warning off. ',
      stackText(analysis)));
  // The choice is not an edit of a setting: the page's edit listener must not mark the shown check results out of date.
  box.addEventListener('input', ev => ev.stopPropagation());
  box.addEventListener('change', ev => { ev.stopPropagation(); draft.addWithoutBuild = box.checked; onChange(box.checked); });
  return {
    block,
    checked: () => box.checked,
    show(on) {
      block.hidden = !on;
      if (!on && box.checked) { box.checked = false; draft.addWithoutBuild = false; onChange(false); }
    },
  };
}
