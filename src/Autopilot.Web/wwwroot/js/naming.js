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

export const PLACEHOLDERS = ['{id}', '{slug}', '{subject}', '{type}', '{title}'];

const SETTINGS_FIELDS = [
  { setting: 'branchTemplate', label: 'Branch name (applied only when {id} is its only placeholder)', fallback: 'autopilot/{id} (the branch prefix and {id}; task branches use it unless the template has only {id})' },
  { setting: 'commitTemplate', label: 'Commit message', fallback: '(plain subject: the commit style)' },
  { setting: 'prTitleTemplate', label: 'Pull request title', fallback: '[autopilot] {title}' },
];

/**
 * The Naming section of the Settings page. The three templates edit `draft` in place; a cleared field is the empty
 * string (the saved template is removed, the default applies), a field never touched stays as loaded.
 * The example updates while typing; Check also compares the templates with the repository history.
 */
export function settingsNamingBlock(draft, {
  projectKey,
  preview = body => post('/wizard/naming', body),
  check = body => post(`/projects/${encodeURIComponent(projectKey)}/setup/naming-check`, body),
} = {}) {
  const box = h('div', { class: 'stack', 'data-part': 'naming' });
  box.append(h('p', { class: 'muted' }, `Placeholders: ${PLACEHOLDERS.join(' ')}. Examples use a sample task. An empty field uses the default.`));
  const rows = new Map();
  const body = () => Object.fromEntries(SETTINGS_FIELDS.map(f => [f.setting, draft[f.setting] ?? null]));

  let run = 0;
  const refresh = async () => {
    const mine = ++run;
    try {
      const result = await preview(body());
      if (mine !== run) return;
      for (const part of result.parts) {
        const r = rows.get(part.setting);
        clear(r.example); clear(r.problems);
        r.example.append('Example: ', h('code', {}, part.example));
        for (const p of part.problems) r.problems.append(h('div', { class: 'banner bad' }, p));
      }
    } catch { /* the save check reports problems */ }
  };

  for (const f of SETTINGS_FIELDS) {
    const input = h('input', { type: 'text', class: 'mono', 'data-part': `naming-${f.setting}`, 'aria-label': f.label, spellcheck: 'false', autocomplete: 'off', placeholder: f.fallback });
    input.value = draft[f.setting] ?? '';
    const example = h('div', { 'data-part': 'naming-example' });
    const problems = h('div', { 'data-part': 'naming-problems' });
    input.addEventListener('input', () => { draft[f.setting] = input.value.trim(); refresh(); });
    const reset = h('button', { type: 'button', class: 'link', 'data-part': `naming-reset-${f.setting}`, onclick: () => { input.value = ''; draft[f.setting] = ''; refresh(); } }, 'Reset to default');
    rows.set(f.setting, { input, example, problems });
    box.append(h('div', { class: 'stack' }, h('label', {}, h('span', { class: 'lbl' }, f.label)), input,
      h('div', { class: 'muted' }, `Default: ${f.fallback} `, reset), example, problems));
  }

  const results = h('div', { 'aria-live': 'polite', 'data-part': 'naming-check-result' });
  const checkBtn = h('button', { type: 'button', 'data-part': 'naming-check' }, 'Check');
  checkBtn.addEventListener('click', async () => {
    clear(results);
    try {
      const r = await check(draft);
      results.append(h('p', {}, r.passed ? badge('All checks passed', 'ok') : badge('Something needs fixing', 'bad')));
      if (!r.hasHistory) results.append(h('p', { class: 'muted' }, 'No git history to compare the templates with.'));
      for (const part of r.parts) {
        results.append(h('div', { class: 'stack' },
          h('div', {}, h('b', {}, SETTINGS_FIELDS.find(f => f.setting === part.setting)?.label ?? part.setting), ': ', h('code', {}, part.template), ' gives ', h('code', {}, part.example)),
          ...part.problems.map(p => h('div', { class: 'banner bad' }, p)),
          ...part.warnings.map(w => h('div', { class: 'banner warn' }, w))));
      }
    } catch (e) {
      results.append(h('div', { class: 'banner bad' }, e.message));
    }
  });
  box.append(h('div', {}, checkBtn), results);
  refresh();
  return box;
}
