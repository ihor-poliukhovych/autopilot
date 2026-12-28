// The unsaved values of the pool settings dialog (#618). Pure functions, so they run in Node.
// The dialog edits a draft; Save sends the fields that differ from what was in effect when the dialog opened.

export const MIN_SELF_CHECK = 5;

/** The draft a dialog starts with: every setting as the field shows it (numbers as the text of the field). */
export function initialDraft(s) {
  return {
    concurrency: s.concurrency,
    overlap: s.overlap ?? 'off',
    serialPaths: (s.serialPaths ?? []).join('\n'),
    unattended: !!s.unattended,
    masterEnabled: !!s.masterEnabled,
    maxAgentRuns: s.maxAgentRuns ? String(s.maxAgentRuns) : '',
    stopAtUsagePercent: String(s.stopAtUsagePercent ?? ''),
    integrationEnabled: !!s.integrationEnabled,
    selfCheckMinutes: String(s.selfCheckMinutes ?? 20),
    taskSignalNoCommitHours: String(s.taskSignalNoCommitHours ?? 3),
  };
}

export const parsePaths = text => String(text ?? '').split(/[\r\n,]+/).map(p => p.trim()).filter(Boolean);

/**
 * What changed against the settings `s`, and what is wrong with it. `change` is the body of PUT .../pool/settings
 * (only the fields that differ); `errors` are plain sentences. With errors nothing may be sent.
 */
export function buildChange(s, draft) {
  const start = initialDraft(s);
  const change = {};
  const errors = [];
  for (const name of ['concurrency', 'overlap', 'unattended', 'masterEnabled', 'integrationEnabled']) {
    if (draft[name] !== start[name]) change[name] = draft[name];
  }
  if (JSON.stringify(parsePaths(draft.serialPaths)) !== JSON.stringify(parsePaths(start.serialPaths))) change.serialPaths = parsePaths(draft.serialPaths);

  const number = (name, label, min, max, allowEmpty) => {
    const text = String(draft[name] ?? '').trim();
    if (text === String(start[name]).trim()) return;
    const n = text === '' ? 0 : Number(text);
    const ok = text === '' ? allowEmpty : Number.isInteger(n) && n >= min && n <= max;
    if (!ok) { errors.push(`${label}: enter a whole number from ${min} to ${max}${allowEmpty ? ', or leave it empty for no limit' : ''}.`); return; }
    change[name] = n;
  };
  number('maxAgentRuns', 'Most agent runs per day', 1, 100000, true);
  number('stopAtUsagePercent', 'Stop at usage limit (not active)', 1, 100, false);
  number('selfCheckMinutes', 'Self-check every (minutes)', MIN_SELF_CHECK, 1440, false);
  number('taskSignalNoCommitHours', 'Task signal after hours without a commit', 1, 168, false);
  return { change, errors };
}

/** True when the draft differs from the open settings, valid or not (a field with a wrong number counts). */
export function isDirty(s, draft) {
  const { change, errors } = buildChange(s, draft);
  return errors.length > 0 || Object.keys(change).length > 0;
}
