// The model behind the sectioned Settings page: which setting belongs to which section, which sections have
// unsaved changes, and what one section sends when it is saved. Pure: no DOM, no requests, so Node can test it.

/**
 * The sections, in the order of the left list. `fields` are draft paths; a section is dirty when one of them
 * differs from the saved value. `required` are the paths that must be filled for the chip to read OK.
 * `steps` are the wizard steps (STEPS in setupform.js) whose components make the body of the section.
 */
export const SECTIONS = [
  { id: 'general', title: 'General', sentence: 'Which repository this is and the branch the agent starts from.',
    steps: [1], fields: ['repositoryFolder', 'key', 'displayName', 'baseBranch'], required: ['repositoryFolder', 'key', 'baseBranch'] },
  { id: 'build', title: 'Build and tests', sentence: 'The commands that must pass before a change can be merged.',
    steps: [2], fields: ['buildCommand', 'testCommand'], required: ['buildCommand', 'testCommand'] },
  { id: 'access', title: 'Access and safety', sentence: 'Where the agent may write and which changes always need a person.',
    steps: [3], fields: ['writablePaths', 'riskPaths', 'testPaths', 'context', 'trust'], required: ['writablePaths'] },
  { id: 'tasks', title: 'Tasks and tracker', sentence: 'Where the work comes from: written here, or read from Azure DevOps.',
    steps: [4], required: ['taskSource'],
    fields: ['taskSource', 'publisher', 'ado.organizationUrl', 'ado.project', 'ado.repository', 'ado.auth', 'ado.query',
      'ado.tokenVariable', 'ado.tenantVariable', 'ado.clientIdVariable', 'ado.clientSecretVariable'] },
  // The pool settings are not in /setup: settingspool.js reads and saves them (PUT /pool/settings), so no draft fields here.
  { id: 'pool', title: 'Pool', sentence: 'How many agents work at once, whether they run without a person, when, and on what budget.',
    steps: [], fields: [], required: [], pool: true },
  // The releases are not in /setup either: releasessettings.js reads and saves them (PUT /releases) with its own button.
  { id: 'releases', title: 'Releases', sentence: 'The releases of this project: their branches, and which one new work goes to.',
    steps: [], fields: [], required: [], releases: true },
  { id: 'agent', title: 'Agent', sentence: 'Who the agent commits as, which model each role uses and its limits.',
    steps: [5], required: ['identity.name', 'identity.email'],
    fields: ['identity.name', 'identity.email', 'triage.model', 'implementer.model', 'reviewer.model', 'masterModel',
      'triage.maxToolCalls', 'implementer.maxToolCalls', 'reviewer.maxToolCalls',
      'implementer.stallCalls', 'triage.timeoutMinutes', 'implementer.timeoutMinutes', 'reviewer.timeoutMinutes',
      'implementer.allowedCommands', 'reviewer.allowedCommands', 'maxFilesChanged', 'maxSourceLinesChanged', 'gatePreset', 'requireTestChange'] },
  { id: 'context', title: 'Context and skills', sentence: 'The documents and repository agent files the agent may read before it works.',
    steps: [], fields: ['repoAssets', 'repoAssetFiles', 'kb.storage', 'kb.folder'], required: [] },
  // The project's MCP servers and the tools per step (ADR 0174): one draft field, `mcp`, built by mcpsettings.js.
  { id: 'mcp', title: 'MCP servers', sentence: 'The servers of the project\'s .mcp.json its agents may use, and the exact tools each step may call.',
    steps: [], fields: ['mcp'], required: [] },
  // The Claude Code account and sign-ins are read from the server (claudeaccount.js, signins.js): no draft fields here.
  { id: 'signin', title: 'Claude sign-in', sentence: 'The Claude Code account the agents use, and its sign-ins. Sign in again at any time.',
    steps: [], fields: [], required: [], signIn: true },
  { id: 'advanced', title: 'Advanced', sentence: 'Everything rare: naming, notifications and updates. Collapsed until you open it.',
    steps: [], fields: [], required: [], rest: true },
];

export const getPath = (obj, path) => path.split('.').reduce((o, k) => (o == null ? o : o[k]), obj);

export function setPath(obj, path, value) {
  const keys = path.split('.');
  const last = keys.pop();
  let o = obj;
  for (const k of keys) {
    if (o[k] == null || typeof o[k] !== 'object') o[k] = {};
    o = o[k];
  }
  o[last] = value;
}

export function deletePath(obj, path) {
  const keys = path.split('.');
  const last = keys.pop();
  let o = obj;
  for (const k of keys) { if (o == null || typeof o !== 'object') return; o = o[k]; }
  if (o != null && typeof o === 'object') delete o[last];
}

const clone = v => (v === undefined ? undefined : JSON.parse(JSON.stringify(v)));
const same = (a, b) => JSON.stringify(a ?? null) === JSON.stringify(b ?? null);
const blank = v => v == null || v === '' || (Array.isArray(v) && v.length === 0);

export const sectionById = id => SECTIONS.find(s => s.id === id);

/**
 * `draft` is the object the form inputs write into; the model keeps the last saved copy of it.
 * `sectionPayload(id)` is what a save of that section sends: the saved settings with only that section's
 * values replaced, so unsaved edits in other sections are never saved by accident.
 */
export function createSettingsModel(draft) {
  let saved = clone(draft);

  // Advanced holds every top-level setting that no other section names (naming, context, repository assets, ...).
  const claimed = new Set(SECTIONS.flatMap(s => s.fields.map(p => p.split('.')[0])));
  const fieldsOf = id => {
    const s = sectionById(id);
    if (!s.rest) return s.fields;
    return [...new Set([...Object.keys(draft), ...Object.keys(saved || {})])].filter(k => !claimed.has(k));
  };
  const dirtyFields = id => fieldsOf(id).filter(p => !same(getPath(draft, p), getPath(saved, p)));
  const isDirty = id => dirtyFields(id).length > 0;

  function sectionPayload(id) {
    const payload = clone(saved);
    for (const p of fieldsOf(id)) {
      const value = getPath(draft, p);
      if (value !== undefined) setPath(payload, p, clone(value));
      else deletePath(payload, p);
    }
    return payload;
  }

  return {
    draft,
    /** A copy of the last saved settings (for the risky-switch check). */
    saved: () => clone(saved),
    isDirty,
    dirtyFields,
    /** The draft paths a section owns (for Advanced: every top-level key no other section names). */
    fieldsOf,
    /**
     * The raw JSON of the Advanced section: its keys only, as an expert would edit them.
     */
    rawJson() {
      const out = {};
      for (const k of fieldsOf('advanced')) if (draft[k] !== undefined) out[k] = draft[k];
      return JSON.stringify(out, null, 2);
    },
    /** Applies edited raw JSON to the draft. Only Advanced keys are accepted; returns { ok, problems }. */
    applyRawJson(text) {
      let parsed;
      try { parsed = JSON.parse(text); } catch (e) { return { ok: false, problems: [`Not valid JSON: ${e.message}`] }; }
      if (parsed == null || typeof parsed !== 'object' || Array.isArray(parsed)) return { ok: false, problems: ['The JSON must be an object.'] };
      const allowed = new Set(fieldsOf('advanced'));
      const foreign = Object.keys(parsed).filter(k => !allowed.has(k) && claimed.has(k));
      if (foreign.length) return { ok: false, problems: [`These belong to other sections: ${foreign.join(', ')}. Change them there.`] };
      for (const k of allowed) if (!(k in parsed)) delete draft[k];
      for (const [k, v] of Object.entries(parsed)) draft[k] = v;
      return { ok: true, problems: [] };
    },
    dirtySections: () => SECTIONS.filter(s => isDirty(s.id)).map(s => s.id),
    sectionPayload,
    /** A value saved outside the sections (the project name): the draft and the saved copy both take it. */
    setSavedValue(path, value) {
      setPath(draft, path, value);
      setPath(saved, path, value);
    },
    /** After a successful save: the section's values become the saved ones. */
    markSaved(id) {
      for (const p of fieldsOf(id)) {
        const value = getPath(draft, p);
        if (value !== undefined) setPath(saved, p, clone(value));
        else deletePath(saved, p);
      }
    },
    /** Undo: the section's values go back to the saved ones. The caller draws the section again. */
    undo(id) {
      for (const p of fieldsOf(id)) {
        const value = getPath(saved, p);
        if (value !== undefined) setPath(draft, p, clone(value));
        else deletePath(draft, p);
      }
    },
    /** 'ok', 'attention' (something required is empty) or 'notset' (all of it empty). */
    status(id) {
      const s = sectionById(id);
      if (!s.required.length) return 'ok';
      const empty = s.required.filter(p => blank(getPath(draft, p)));
      if (!empty.length) return 'ok';
      return empty.length === s.required.length ? 'notset' : 'attention';
    },
  };
}

export const STATUS_TEXT = { ok: 'OK', attention: 'Needs attention', notset: 'Not set' };
