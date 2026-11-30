import { post } from './api.js';
import { h, clear, badge } from './dom.js';

// The Naming section of the review page: the branch, commit and pull request title templates, each with a
// detected / default / edited marker, the evidence from the history and a live example built from a sample task.
// `naming` is what the analysis returned (detected values, evidence, warnings); the editable values live in the draft.

const KEYS = ['branchTemplate', 'commitTemplate', 'prTitleTemplate'];

/** 'default' when empty, 'detected' when equal to the detected template, else 'edited'. */
export function markerOf(value, detected) {
  const v = String(value ?? '').trim();
  if (!v) return 'default';
  return detected && v === detected ? 'detected' : 'edited';
}

const MARKER_KIND = { detected: 'ok', default: 'warn', edited: 'info' };

/**
 * @param draft the wizard draft; its three template fields are edited in place
 * @param naming the NamingView of the analysis (null when the draft has none)
 * @param onValidity called with true/false after every preview: false blocks creating the project
 */
export function namingBlock(draft, naming, { onValidity = () => {}, preview = body => post('/wizard/naming', body) } = {}) {
  const box = h('div', { class: 'stack', 'data-part': 'naming' });
  if (!naming) {
    box.append(h('p', { class: 'muted' }, 'No naming information is available for this draft. Start again to analyze the folder.'));
    return box;
  }
  if (naming.note) box.append(h('p', {}, badge('No history', 'warn'), ' ', naming.note));
  box.append(h('p', { class: 'muted' }, `Examples use a sample task: ${naming.sample.id} "${naming.sample.title}". Placeholders: {id} {slug} {subject} {type} {title}.`));

  const rows = new Map();
  for (const part of naming.parts) {
    const input = h('input', { type: 'text', class: 'mono', 'data-part': `naming-${part.setting}`, 'aria-label': part.label, spellcheck: 'false', autocomplete: 'off', placeholder: part.defaultValue });
    input.value = draft[part.setting] ?? '';
    const markerBox = h('span', { 'data-part': 'naming-marker' });
    const evidence = h('div', { class: 'muted ev', 'data-part': 'naming-evidence' }, part.evidence,
      part.evidenceExamples?.length ? ` e.g. ${part.evidenceExamples.map(e => `"${e}"`).join(', ')}` : '');
    const example = h('div', { 'data-part': 'naming-example' });
    const problems = h('div', { 'data-part': 'naming-problems' });
    const warnings = h('div', { 'data-part': 'naming-warnings' }, part.warnings.map(w => h('div', { class: 'banner warn' }, w)));
    rows.set(part.setting, { input, markerBox, example, problems, part });
    input.addEventListener('input', () => {
      const v = input.value.trim();
      draft[part.setting] = v ? v : null;
      refresh();
    });
    box.append(h('div', { class: 'evidence-row stack' },
      h('label', {}, h('span', { class: 'lbl' }, part.label), ' ', markerBox), input, evidence, example, problems, warnings));
  }

  const show = (setting, marker, result) => {
    const r = rows.get(setting);
    clear(r.markerBox); clear(r.example); clear(r.problems);
    r.markerBox.append(badge(marker, MARKER_KIND[marker] || ''));
    if (marker === 'default') r.markerBox.append(' ', h('span', { class: 'muted' }, `default: ${r.part.defaultValue}`));
    r.example.append('Example: ', h('code', {}, result?.example ?? ''));
    for (const p of result?.problems ?? []) r.problems.append(h('div', { class: 'banner bad' }, p));
  };

  let run = 0;
  const refresh = async () => {
    const mine = ++run;
    for (const part of naming.parts) show(part.setting, markerOf(draft[part.setting], part.detectedValue), null);
    try {
      const result = await preview(Object.fromEntries(KEYS.map(k => [k, draft[k] ?? null])));
      if (mine !== run) return;
      for (const part of result.parts) show(part.setting, markerOf(draft[part.setting], naming.parts.find(p => p.setting === part.setting)?.detectedValue), part);
      onValidity(result.valid);
    } catch {
      if (mine === run) onValidity(true); // the server checks again when the project is saved
    }
  };

  // The draft may have been restored with edited templates, so the analysis' example, problems and validity can be
  // stale: show the markers now and re-check the draft's actual values with the server.
  // The analysis' own example is only used for a part the draft left empty; the refresh replaces everything anyway.
  for (const part of naming.parts) {
    const untouched = !String(draft[part.setting] ?? '').trim();
    show(part.setting, markerOf(draft[part.setting], part.detectedValue), untouched ? { example: part.example, problems: part.problems } : null);
  }
  onValidity(naming.parts.every(p => !String(draft[p.setting] ?? '').trim()) ? naming.valid : true);
  refresh();
  return box;
}
