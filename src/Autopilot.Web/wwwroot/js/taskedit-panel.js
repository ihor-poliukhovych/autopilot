import { h } from './dom.js';
import { section } from './taskedit-section.js';

/** The side panel sections, in display order. */
export const SECTION_NAMES = ['Labels', 'Paths', 'Parent group', 'Triage', 'Pool'];

/** The side panel shell: five collapsible sections with empty bodies. `sections` maps a name to the section element. */
export function sidePanel() {
  const sections = {};
  const el = h('aside', { class: 'te-panel', 'aria-label': 'Task details' });
  for (const name of SECTION_NAMES) {
    sections[name] = section({ label: name });
    el.append(sections[name]);
  }
  el.sections = sections;
  return el;
}
