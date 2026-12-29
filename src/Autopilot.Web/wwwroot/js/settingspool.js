// The Pool section of the Settings page: its fields, defaults and what a save sends. Pure: no DOM, no requests,
// so Node can test it. The pool settings are not part of /setup: they are read from GET /pool/status (settings)
// and saved with PUT /pool/settings, whose body fields (PoolSettingsBody in Operations.cs) are the `key`s below.

/** `key` is the field name PUT /pool/settings accepts and the name in the settings the status read returns. */
export const POOL_FIELDS = [
  { key: 'concurrency', label: 'Agents at once', def: 1, min: 1 },
  { key: 'unattended', label: 'Run without a person', def: false },
  { key: 'maxAgentRuns', label: 'Most agent runs per day', def: null, min: 1, max: 100000 },
  { key: 'stopAtUsagePercent', label: 'Stop at usage limit', def: 80, min: 1, max: 100, unit: '%',
    hint: 'Not active: no usage source is connected, so this stops nothing. The value is kept for later.' },
  { key: 'integrationEnabled', label: 'Integration branch', def: true },
  { key: 'masterEnabled', label: 'Pool master', def: true, more: true },
  { key: 'overlap', label: 'Tasks that share files', def: 'off', more: true },
  { key: 'serialPaths', label: 'Hot files', def: [], more: true },
  { key: 'selfCheckMinutes', label: 'Self-check every (minutes)', def: 20, min: 5, max: 1440, more: true },
  { key: 'taskSignalNoCommitHours', label: 'Task signal after hours without a commit', def: 3, min: 1, max: 168, more: true },
  { key: 'maxCpuPercent', label: 'Most CPU before a new agent', def: 75, min: 1, max: 100, unit: '%', more: true,
    hint: "No new agent starts while the machine's CPU is above this. 100 turns the check off." },
  { key: 'maxMemoryPercent', label: 'Most memory before a new agent', def: 80, min: 1, max: 100, unit: '%', more: true,
    hint: "No new agent starts while the machine's memory is above this. 100 turns the check off." },
];

export const poolField = key => POOL_FIELDS.find(f => f.key === key);

const clone = v => (v === undefined ? undefined : JSON.parse(JSON.stringify(v)));
const same = (a, b) => JSON.stringify(a ?? null) === JSON.stringify(b ?? null);

/** The default as a hint: "Default: 1", "Default: off", "Default: no limit". */
export function poolDefaultText(f) {
  if (f.def === null) return 'Default: no limit';
  if (typeof f.def === 'boolean') return `Default: ${f.def ? 'on' : 'off'}`;
  if (Array.isArray(f.def)) return 'Default: none';
  return `Default: ${f.def}${f.unit || ''}`;
}

/** A problem with one value, or null. Mirrors what the server refuses. */
export function poolProblem(f, value) {
  if (f.key === 'maxAgentRuns' && (value === null || value === 0)) return null; // empty: no limit
  if (f.min !== undefined && (!Number.isInteger(value) || value < f.min || (f.max !== undefined && value > f.max))) {
    return `${f.label}: enter a whole number from ${f.min}${f.max !== undefined ? ` to ${f.max}` : ' up'}.`;
  }
  return null;
}

/**
 * `settings` is the `settings` object of the pool status. The draft holds the same keys. `payload()` sends only the
 * changed fields (null on the server means "leave as it is"), under the server's own field names.
 */
export function createPoolModel(settings) {
  const pick = s => Object.fromEntries(POOL_FIELDS.map(f => [f.key, clone(s[f.key] ?? (f.key === 'serialPaths' ? [] : f.key === 'overlap' ? 'off' : null))]));
  let saved = pick(settings);
  const draft = pick(settings);
  const dirtyFields = () => POOL_FIELDS.filter(f => !same(draft[f.key], saved[f.key])).map(f => f.key);
  return {
    draft,
    dirtyFields,
    isDirty: () => dirtyFields().length > 0,
    payload() {
      const out = {};
      for (const k of dirtyFields()) {
        const v = draft[k];
        out[k] = k === 'maxAgentRuns' ? (v ?? 0) : clone(v); // 0 is how the server is told "no limit"
      }
      return out;
    },
    problems: () => dirtyFields().map(k => poolProblem(poolField(k), draft[k])).filter(Boolean),
    markSaved() { saved = clone(draft); },
    undo() { for (const f of POOL_FIELDS) draft[f.key] = clone(saved[f.key]); },
    reset(key) { const f = poolField(key); draft[key] = clone(f.def); },
    canReset: key => !same(draft[key], poolField(key).def),
    saved: () => clone(saved),
  };
}

/** The risky switch of this section: unattended mode newly turned on. Needs a confirm before the save. */
export function poolRiskWarnings(draft, saved) {
  const out = [];
  if (draft.unattended && !(saved && saved.unattended)) {
    out.push({ id: 'unattended', title: 'Run without a person',
      text: 'The pool will answer questions itself and keep going while nobody watches. Questions about secrets and paid services still wait for you, and nothing is merged into the base branch.' });
  }
  return out;
}
