// Defaults, "More options" and risky switches of the Settings sections. Pure: no DOM, no requests, so Node can test it.

/**
 * One rule per setting that shows a default hint and a "reset to default" link. `label` is the label the wizard step
 * gives the field (the page finds the field by it), `more` puts the field under "More options", and `def` is the
 * built-in default (`detectable`: a tool-detected value, when there is one, is the default instead).
 */
export const FIELD_RULES = {
  general: [
    { path: 'baseBranch', label: 'Base branch', def: 'main', detectable: true },
  ],
  build: [
    { path: 'buildCommand', label: 'Build command', def: '', detectable: true, none: 'none: press "Detect from the repository" for a suggestion' },
    { path: 'testCommand', label: 'Test command', def: '', detectable: true, none: 'none: press "Detect from the repository" for a suggestion' },
  ],
  access: [
    { path: 'writablePaths', label: 'Writable paths', def: ['src/**', 'tests/**'], detectable: true },
    { path: 'riskPaths', label: 'Risk paths', def: [], more: true, detectable: true, none: 'none' },
    { path: 'testPaths', label: 'Test files', def: [], more: true, detectable: true, none: 'none' },
    { path: 'context', label: 'Context documents', def: [], more: true, none: 'none' },
  ],
};

export const TRUST_DEFAULT = 'ask';

export const rulesOf = id => FIELD_RULES[id] || [];

const clone = v => JSON.parse(JSON.stringify(v));

/** The value a reset puts back: the detected one when the tool found one, else the built-in default. */
export function defaultFor(rule, detected) {
  const d = detected && detected[rule.path];
  if (rule.detectable && d) return clone(d.value);
  return clone(rule.def);
}

/** The default as a hint line: "Default: main" or "Default: none". */
export function defaultText(rule, detected) {
  const v = defaultFor(rule, detected);
  const empty = v == null || v === '' || (Array.isArray(v) && v.length === 0);
  if (empty) return `Default: ${rule.none || 'empty'}`;
  return `Default: ${Array.isArray(v) ? v.join(', ') : v}`;
}

/**
 * Detected values from a /wizard/analyze result, per draft path, each with the reason (the file or rule behind it).
 * A list setting (paths) joins its entries' evidence.
 */
export function detectedFrom(analysis) {
  const out = {};
  if (!analysis) return out;
  const one = (path, d) => { if (d && d.value) out[path] = { value: d.value, reason: d.evidence || '' }; };
  const many = (path, list) => {
    if (!list || !list.length) return;
    out[path] = { value: list.map(d => d.value), reason: [...new Set(list.map(d => d.evidence).filter(Boolean))].slice(0, 3).join('; ') };
  };
  one('baseBranch', analysis.baseBranch);
  one('buildCommand', analysis.build);
  one('testCommand', analysis.test);
  many('writablePaths', analysis.writablePaths);
  many('riskPaths', analysis.riskPaths);
  many('testPaths', analysis.testPaths);
  return out;
}

const same = (a, b) => JSON.stringify(a ?? null) === JSON.stringify(b ?? null);

/** True when the current value is the one the tool detected (the badge shows then). */
export const isDetectedValue = (rule, value, detected) => !!(detected && detected[rule.path]) && same(value, detected[rule.path].value);

/** True when the value is not the default yet (the reset link shows then). */
export const canReset = (rule, value, detected) => !same(value, defaultFor(rule, detected));

// A pattern that lets the agent write nearly everywhere: the whole repository or every file of any folder.
const WIDE = /^(\.\/|\/)?(\*{1,2}|\*{2}\/\*+|\*{2}\/\*\.\*|\*\/\*{2}|\.)$/;
export const isWidePattern = p => WIDE.test(String(p).trim());

/**
 * The risky switches a section has newly turned on (compared with the saved value): wide writable paths and trust
 * high. Each is a short plain warning that needs a confirm before the section is saved.
 */
export function riskWarnings(sectionId, draft, saved) {
  const out = [];
  if (sectionId === 'tasks') {
    // The publisher follows the task source: a remote source sends drafts to that remote (ADR 0126).
    const was = saved && saved.taskSource;
    if (was === 'local' && draft.taskSource && draft.taskSource !== 'local') {
      out.push({ id: 'publisher-remote', title: 'Drafts will leave this computer',
        text: 'The publisher changes from local to a remote one: drafts will be pushed and opened as pull requests on the remote instead of staying on this computer.' });
    }
    return out;
  }
  if (sectionId !== 'access') return out;
  const wide = list => (list || []).filter(isWidePattern);
  const newWide = wide(draft.writablePaths).filter(p => !wide(saved && saved.writablePaths).includes(p));
  if (newWide.length) {
    out.push({ id: 'wide-paths', title: 'Wide writable paths',
      text: `${newWide.join(', ')} lets the agent change almost every file in the repository, including build and deployment files. Prefer the folders it really needs, such as src/** and tests/**.` });
  }
  if (draft.trust === 'high' && (!saved || saved.trust !== 'high')) {
    out.push({ id: 'trust-high', title: 'Trust level High',
      text: 'High means only high-risk results need close review, so most drafts get a lighter look. It is stored now and not active yet. Keep Ask unless you have reviewed many drafts.' });
  }
  return out;
}

const pathValue = (obj, path) => path.split('.').reduce((o, k) => (o == null ? o : o[k]), obj);

/** One value as plain text for the list of changes. */
export function valueText(v) {
  if (v == null || v === '' || (Array.isArray(v) && v.length === 0)) return '(empty)';
  if (typeof v === 'boolean') return v ? 'on' : 'off';
  if (Array.isArray(v)) return v.join(', ');
  return typeof v === 'object' ? JSON.stringify(v) : String(v);
}

/**
 * The values that differ between two copies of the settings, after a save: `{ path, label, old, new }` for each
 * path in `paths` whose value changed, and nothing for the others. `labelOf` names a path.
 */
export function changedValues(paths, before, after, labelOf) {
  return paths
    .filter(p => !same(pathValue(before, p), pathValue(after, p)))
    .map(p => ({ path: p, label: labelOf(p), old: valueText(pathValue(before, p)), new: valueText(pathValue(after, p)) }));
}

/** Whether a save may go on: nothing risky, or the person confirmed. `ask` is the confirm dialog (dom.js). */
export async function confirmGate(sectionId, draft, saved, ask) {
  const warnings = riskWarnings(sectionId, draft, saved);
  if (!warnings.length) return true;
  return !!(await ask({ title: 'Confirm a risky setting', confirm: 'Save anyway', danger: true,
    body: warnings.map(w => `${w.title}: ${w.text}`).join('\n\n') }));
}
