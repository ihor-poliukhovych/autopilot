import { h } from './dom.js';
import { section } from './taskedit-section.js';
import { LabelChips } from './taskedit-labels.js';
import { PathChips } from './taskedit-paths.js';
import { ParentSelect } from './taskedit-parent.js';
import { TriageCard } from './taskedit-triage.js';
import { PoolCard } from './taskedit-pool.js';

/** The side panel sections, in display order. */
export const SECTION_NAMES = ['Labels', 'Paths', 'Parent group', 'Triage', 'Pool'];

/** Sections that only work on a saved task, and their summary in new-task mode. */
const AFTER_FIRST_SAVE = ['Triage', 'Pool'];
export const AFTER_FIRST_SAVE_TEXT = 'after the first save';

/**
 * The side panel shell: five collapsible sections. Only Labels is filled, and only when the editor supplies
 * `labels` (a list), with `onLabels(list)` and `readOnly` for tracker projects. `sections` maps a name to the
 * section element; `labelChips` is the chips element (use its `setLabels`) when present.
 * `isNew` (new-task mode) collapses and disables Triage and Pool; `setNew(false)` enables them after the first save.
 */
export function sidePanel({ labels, onLabels, readOnly = false, paths, onPaths, parent, triage, pool, isNew = false } = {}) {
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
  // Paths stay editable in tracker projects, so readOnly is not passed on.
  if (Array.isArray(paths)) {
    el.pathChips = PathChips(paths, onPaths);
    sections.Paths.body.append(el.pathChips);
  }
  if (parent) {
    el.parentSelect = ParentSelect(parent);
    sections['Parent group'].body.append(el.parentSelect);
  }
  if (triage) {
    el.triageCard = TriageCard({ ...triage, onStale: stale => sections.Triage.setChanged(stale) });
    sections.Triage.body.append(el.triageCard);
  }
  if (pool) {
    el.poolCard = PoolCard(pool);
    sections.Pool.body.append(el.poolCard);
  }
  el.sections = sections;
  // New-task mode: Triage and Pool need a saved task, so they stay collapsed and say so.
  el.setNew = value => {
    for (const name of AFTER_FIRST_SAVE) {
      sections[name].setDisabled(value);
      sections[name].setSummary(value ? AFTER_FIRST_SAVE_TEXT : '');
    }
  };
  el.setNew(!!isNew);
  return el;
}
