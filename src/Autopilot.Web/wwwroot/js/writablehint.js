// The New task form warns when the text names a file outside the writable paths (task 595). The form calls writableHint() once.
import { get } from './api.js';
import { h, clear, put } from './dom.js';
import { outsideWarning } from './writablepaths.js';

/**
 * Puts a warning box into `form`, right under the first field (the title), and keeps it up to date while the person types in `inputs`.
 * The writable paths are read once from the project's settings; when they cannot be read, nothing is shown.
 */
export function writableHint(form, key, inputs, { read = () => get(`/projects/${encodeURIComponent(key)}/setup`) } = {}) {
  const box = h('div', { class: 'banner warn writable-hint', role: 'status', 'aria-live': 'polite', 'data-part': 'writable-hint', hidden: true });
  form.insertBefore(box, inputs[0].closest('label') ? inputs[0].closest('label').nextSibling : form.lastElementChild);
  let patterns = null;
  const refresh = () => {
    const warning = patterns ? outsideWarning(inputs.map(i => i.value).join('\n'), patterns) : '';
    clear(box);
    box.hidden = !warning;
    if (warning) put(box, warning, ' ', h('a', { href: `#/p/${encodeURIComponent(key)}/settings` }, 'Change writable paths'));
  };
  for (const input of inputs) input.addEventListener('input', refresh);
  Promise.resolve().then(read).then(draft => { patterns = draft?.writablePaths || null; refresh(); }).catch(() => {});
  return refresh;
}
