// Search across every setting of the Settings page. Pure: no DOM, no requests, so Node can test it.
// Each entry says which section holds the setting; the page opens that section when a result is chosen.
import { SECTIONS } from './settingsmodel.js';
import { POOL_FIELDS } from './settingspool.js';

/** Plain names (and words people may type) for the setting paths of the sections. A path without one is found by its key. */
export const LABELS = {
  repositoryFolder: 'Repository folder', key: 'Project key', displayName: 'Project name', baseBranch: 'Base branch',
  buildCommand: 'Build command', testCommand: 'Test command',
  writablePaths: 'Writable paths', riskPaths: 'Risk paths', testPaths: 'Test files', context: 'Context documents', trust: 'Trust level',
  taskSource: 'Task source (local or Azure DevOps)',
  publisher: 'Where drafts go (this computer, Azure DevOps or GitHub)',
  'ado.organizationUrl': 'Azure DevOps organization URL', 'ado.project': 'Azure DevOps project', 'ado.repository': 'Azure DevOps repository',
  'ado.auth': 'Azure DevOps sign-in method', 'ado.query': 'Azure DevOps query',
  'ado.tokenVariable': 'Token variable (PAT)', 'ado.tenantVariable': 'Tenant variable', 'ado.clientIdVariable': 'Client id variable',
  'ado.clientSecretVariable': 'Client secret variable',
  'identity.name': 'Agent commit name', 'identity.email': 'Agent commit email',
  'triage.model': 'Triage model', 'implementer.model': 'Implementer model', 'reviewer.model': 'Reviewer model', masterModel: 'Pool master model',
  'triage.maxToolCalls': 'Triage tool call ceiling', 'implementer.maxToolCalls': 'Implementer tool call ceiling', 'reviewer.maxToolCalls': 'Reviewer tool call ceiling',
  'implementer.stallCalls': 'Implementer stall check (calls without a change)',
  'triage.timeoutMinutes': 'Triage run timeout (minutes)', 'implementer.timeoutMinutes': 'Implementer run timeout (minutes)', 'reviewer.timeoutMinutes': 'Reviewer run timeout (minutes)',
  'implementer.allowedCommands': 'Implementer allowed commands', 'reviewer.allowedCommands': 'Reviewer allowed commands',
  maxFilesChanged: 'Most files changed', maxSourceLinesChanged: 'Most source lines changed', gatePreset: 'Gate preset', requireTestChange: 'Require a test change',
  repoAssets: 'Repository agent files and skills',
  repoAssetFiles: 'Repository agent files chosen one by one',
  mcp: 'MCP servers and tools for agents',
};

const sectionTitle = id => SECTIONS.find(s => s.id === id).title;
const spaced = k => k.replace(/([a-z0-9])([A-Z])/g, '$1 $2').replace(/[._-]+/g, ' ').toLowerCase();

/**
 * Every setting as { id, label, section, sectionTitle }: the draft paths of the sections, the pool fields
 * (id `pool.<key>`) and every top-level key of the draft that no section names (Advanced). A setting whose path is in
 * `planned` does nothing yet and is left out.
 */
export function buildIndex(draft = {}, planned = new Set()) {
  const out = [];
  const seen = new Set();
  const add = (id, label, section) => { if (!seen.has(id) && !planned.has(id)) { seen.add(id); out.push({ id, label, section, sectionTitle: sectionTitle(section) }); } };
  for (const s of SECTIONS) for (const p of s.fields) add(p, LABELS[p] || spaced(p), s.id);
  for (const f of POOL_FIELDS) add(`pool.${f.key}`, f.label, 'pool');
  add('schedule', 'Pool schedule', 'pool');
  add('claudeSignIn', 'Claude sign-in: sign in again, login, account', 'signin');
  const claimed = new Set(SECTIONS.flatMap(s => s.fields.map(p => p.split('.')[0])));
  for (const k of Object.keys(draft)) if (!claimed.has(k)) add(k, LABELS[k] || spaced(k), 'advanced');
  return out;
}

/** Entries that match every word of the query in the label, the key or the section title; the best first. */
export function search(index, query) {
  const words = String(query || '').toLowerCase().split(/\s+/).filter(Boolean);
  if (!words.length) return [];
  const scored = [];
  for (const e of index) {
    const hay = `${e.label} ${e.id} ${spaced(e.id)} ${e.sectionTitle}`.toLowerCase();
    if (!words.every(w => hay.includes(w))) continue;
    const q = words.join(' ');
    const score = e.id.toLowerCase() === q ? 0 : e.label.toLowerCase().startsWith(q) ? 1 : e.label.toLowerCase().includes(q) ? 2 : 3;
    scored.push({ e, score });
  }
  return scored.sort((a, b) => a.score - b.score).map(x => x.e);
}
