import { h, badge } from './dom.js';

/**
 * What the page says about a saved knowledge or decision change (ADR 0030). The server answers with an "update" part:
 * mode "pull-request" (committed on the kb/updates branch, with the draft pull request number) or mode "working-tree"
 * (a project without a remote: the files stay as uncommitted changes).
 */
export function savedText(text, update) {
  if (update?.mode === 'pull-request') return update.number ? `${text} Pending in PR #${update.number}.` : `${text} Committed on ${update.branch}.`;
  if (update?.mode === 'workspace') return `${text} Kept in the workspace: nothing was committed or pushed.`;
  return `${text} Not committed: this project has no remote, so the files stay as uncommitted changes.`;
}

/** The label of a change that waits in the pull request. */
export const pendingLabel = pending => (pending?.number ? `Pending in PR #${pending.number}` : 'Pending in the pull request');

/** The set of repository paths that wait in the pull request. */
export const pendingPaths = pending => new Set((pending?.files || []).map(f => f.path));

/** A small badge for a row whose file waits in the pull request, or null. */
export function pendingBadge(pending, path) {
  return pendingPaths(pending).has(path) ? badge(pendingLabel(pending), 'info') : null;
}

/** The note above a list: the pull request that carries the pending changes and their files. Null when nothing waits. */
export function pendingNote(pending) {
  if (!pending?.files?.length) return null;
  const link = pending.url ? h('a', { href: pending.url, target: '_blank', rel: 'noopener' }, pendingLabel(pending)) : pendingLabel(pending);
  return h('div', { class: 'kb-pending small', 'data-part': 'kb-pending' },
    h('p', {}, link, `: ${pending.files.length} ${pending.files.length === 1 ? 'file waits' : 'files wait'} for a person to merge it. Agents read the merged files.`),
    h('ul', { class: 'mono small' }, pending.files.map(f => h('li', {}, `${f.state} ${f.path}`))));
}
