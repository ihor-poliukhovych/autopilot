import { h } from './dom.js';
import { section } from './taskedit-section.js';
import { LabelChips } from './taskedit-labels.js';

/** The side panel sections, in display order. */
export const SECTION_NAMES = ['Labels', 'Paths', 'Parent group', 'Triage', 'Pool'];

/**
 * The side panel shell: five collapsible sections. Only Labels is filled, and only when the editor supplies
 * `labels` (a list), with `onLabels(list)` and `readOnly` for tracker projects. `sections` maps a name to the
 * section element; `labelChips` is the chips element (use its `setLabels`) when present.
 */
export function sidePanel({ labels, onLabels, readOnly = false } = {}) {
  const sections = {};
  const el = h('aside', { class: 'te-panel', 'aria-label': 'Task details' });
  for (const name of SECTION_NAMES) {
    sections[name] = section({ label: name });
    el.append(sections[name]);
  }
  if (Array.isArray(labels)) {
    el.labelChips = LabelChips(labels, onLabels, { readOnly });
    sections.Labels.body.append(el.labelChips);
  }
  el.sections = sections;
  return el;
}
