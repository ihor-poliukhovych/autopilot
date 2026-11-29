// The rule documents the analyzer found on the base commit, one checkbox each, all off by default.
// Ticking a box adds its path to draft.context (the saved "Context documents" list); unticking removes it.
import { h } from './dom.js';

function size(bytes) {
  const n = Number(bytes) || 0;
  return n < 1024 ? `${n} B` : `${(n / 1024).toFixed(1)} KB`;
}

/**
 * `documents` is analysis.context: { value, evidence, size, preview, importedBy }. `warning` is the note that the text
 * is instructions from the repository. `onchange(list)` runs after each tick with the new draft.context.
 * Returns null when nothing was found.
 */
export function contextPicker(draft, documents, warning, onchange) {
  if (!documents || !documents.length) return null;
  if (!Array.isArray(draft.context)) draft.context = [];
  const rows = documents.map(d => {
    const box = h('input', { type: 'checkbox', class: 'context-pick', 'data-path': d.value, 'aria-label': `Give ${d.value} to every agent run` });
    box.checked = draft.context.includes(d.value); // off unless the person ticked it before (the draft starts empty)
    box.addEventListener('change', () => {
      const others = draft.context.filter(p => p !== d.value);
      draft.context = box.checked ? [...others, d.value] : others;
      if (onchange) onchange(draft.context);
    });
    return h('label', { class: 'radio-line context-doc' }, box,
      h('span', {},
        h('code', {}, d.value), ' ', h('span', { class: 'muted' }, size(d.size)),
        h('div', { class: 'hint' }, d.evidence),
        d.preview ? h('pre', { class: 'context-preview' }, d.preview) : null));
  });
  return h('fieldset', { class: 'context-picker' },
    h('legend', {}, 'Rule documents found in the repository'),
    h('div', { class: 'banner warn context-warning' }, warning),
    h('div', { class: 'stack' }, rows));
}
