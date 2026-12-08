// The repository-assets switches as plain data (no DOM): the value <-> switches mapping, the rules between the
// switches, and the size text. Used by repoassets.js; tested in Node.

export const NONE = 'none';
export const RULES = 'rules';
export const RULES_AND_SKILLS = 'rules+skills';
export const VALUES = [NONE, RULES, RULES_AND_SKILLS];

/** The switch state for a repoAssets value. MCP and settings are never on. An unknown value turns everything off. */
export function switchesFor(value) {
  return { rules: value === RULES || value === RULES_AND_SKILLS, skills: value === RULES_AND_SKILLS, mcp: false };
}

/** The repoAssets value for a switch state. Skills without rules is not a value, so skills always means rules+skills. */
export function valueFor(state) {
  if (state.skills) return RULES_AND_SKILLS;
  if (state.rules) return RULES;
  return NONE;
}

/**
 * The switch state after a person flips one switch. Skills on also turns rules on; rules off also turns skills off.
 * The MCP and settings switch is locked: flipping it changes nothing.
 */
export function toggle(state, which, on) {
  if (which === 'mcp') return { ...state, mcp: false };
  const next = { ...state, [which]: !!on, mcp: false };
  if (which === 'skills' && on) next.rules = true;
  if (which === 'rules' && !on) next.skills = false;
  return next;
}

/** The selected files after a person ticks or unticks one. Paths are kept once, in order. */
export function toggleFile(files, path, on) {
  const rest = (files || []).filter(f => f !== path);
  return on ? [...rest, path] : rest;
}

/** Selected paths that are no longer found among the detected files (renamed or deleted since). */
export function missingFiles(files, view) {
  const found = new Set((view?.groups || []).flatMap(g => (g.files || []).map(f => f.relativePath)));
  return (files || []).filter(f => !found.has(f));
}

/** True when no group has a file. */
export function isEmpty(view) {
  return !view || !(view.groups || []).some(g => (g.files || []).length);
}

/** A size in bytes as short text: 512 B, 1.5 KB, 2.0 MB. */
export function formatSize(bytes) {
  const n = Number(bytes) || 0;
  if (n < 1024) return `${n} B`;
  if (n < 1024 * 1024) return `${(n / 1024).toFixed(1)} KB`;
  return `${(n / (1024 * 1024)).toFixed(1)} MB`;
}

/** The total size of the files of a group. */
export function groupSize(group) {
  return (group.files || []).reduce((sum, f) => sum + (Number(f.sizeBytes) || 0), 0);
}
