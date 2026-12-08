// The Releases section of Settings, without the page (task 198): the rows a person edits, the checks that mirror what the
// server refuses (ReleaseCatalog.Validate), and the body PUT /releases takes. Pure, so Node can test it.

export const STATES = ['current', 'upcoming', 'shipped'];

export const blankRelease = () => ({ name: '', branch: '', iteration: '', start: '', end: '', state: 'upcoming' });

/** The editable draft from what GET /releases returned. */
export function draftOf(view) {
  return {
    items: (view?.releases ?? []).filter(r => !r.fromBranch).map(r => ({ name: r.name, branch: r.branch, iteration: r.iteration ?? '', start: r.start ?? '', end: r.end ?? '', state: r.state })),
    defaultForNewTasks: view?.defaultForNewTasks ?? '',
    branchPattern: view?.branchPattern ?? '',
  };
}

/** The releases found from branches that match the pattern: shown read only, never saved. */
export const discoveredOf = view => (view?.releases ?? []).filter(r => r.fromBranch);

/** What is wrong with a branch pattern (mirrors ReleaseCatalog.ValidatePattern); null when it is fine or unset. */
export function patternProblem(pattern) {
  const p = (pattern ?? '').trim();
  if (!p) return null; // empty in the field means: no pattern
  if (/[\s\x00-\x1f~^:?[\\,]/.test(p) || p.includes('..') || p.includes('//') || p.startsWith('/') || p.endsWith('/') || p.startsWith('-') || p.endsWith('.') || p.includes('@{'))
    return `The branch pattern "${p}" is not a valid git branch pattern. Use letters, digits, "/", "-", "_" and "." with one "*", for example release/*.`;
  return p.split('*').length - 1 !== 1 ? `The branch pattern "${p}" needs exactly one * (it stands for the release name), for example release/*.` : null;
}

/** Every problem with the draft, in plain words. The server checks again when the settings are saved. */
export function problemsOf(draft) {
  const out = [];
  const seen = new Set();
  draft.items.forEach((r, i) => {
    const at = `Release ${i + 1}`;
    const name = (r.name ?? '').trim();
    if (!name || name.includes(',')) out.push(`${at}: give it a short name without a comma, such as 7.14.`);
    else if (seen.has(name.toLowerCase())) out.push(`${at}: the name "${name}" is used twice.`);
    else seen.add(name.toLowerCase());
    if (!(r.branch ?? '').trim()) out.push(`${at}: name the branch its work targets, for example release/7.14.`);
    if (!STATES.includes(r.state)) out.push(`${at}: the state must be one of ${STATES.join(', ')}.`);
    if (r.start && r.end && r.end < r.start) out.push(`${at}: the end date is before the start date.`);
  });
  if (draft.items.filter(r => r.state === 'current').length > 1) out.push('Only one release can be current.');
  const pat = patternProblem(draft.branchPattern);
  if (pat) out.push(pat);
  const dflt = (draft.defaultForNewTasks ?? '').trim();
  if (dflt && !seen.has(dflt.toLowerCase())) out.push(`The default for new tasks, "${dflt}", is not a defined release.`);
  return out;
}

/** The body of PUT /releases. */
export function payloadOf(draft) {
  return {
    items: draft.items.map(r => ({ name: r.name.trim(), branch: r.branch.trim(), iteration: r.iteration.trim() || null, start: r.start || null, end: r.end || null, state: r.state })),
    defaultForNewTasks: (draft.defaultForNewTasks ?? '').trim() || null,
    branchPattern: (draft.branchPattern ?? '').trim() || null,
  };
}

export const sameDraft = (a, b) => JSON.stringify(payloadOf(a)) === JSON.stringify(payloadOf(b));
