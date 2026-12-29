import { h, clear } from './dom.js';
import { btn } from './buttons.js';

// The parts of the summary step: the list of what will be created and the confirm of the agent's identity.

// Agent commits use the placeholder author unless someone chooses one. While the draft still has it, the summary asks:
// use the repository's git author when it has one, or keep the placeholder on purpose.
export const isPlaceholderIdentity = draft => draft.identity.name === 'Autopilot' && draft.identity.email === 'autopilot@localhost';

/**
 * `state.identityKept` lasts across draws (the wizard makes `state` once). `persist` saves the draft, `draw` draws the page again.
 */
export function identityConfirm({ draft, analysis, state, persist, draw }) {
  const box = h('div', { 'data-part': 'identity-confirm' });
  const redraw = () => {
    clear(box);
    if (!isPlaceholderIdentity(draft) || state.identityKept) return;
    const git = analysis && analysis.gitAuthor && analysis.gitAuthor.name && analysis.gitAuthor.email ? analysis.gitAuthor : null;
    const keep = btn({ label: 'Keep the placeholder', kind: 'text', attrs: { 'data-part': 'identity-keep' }, onclick: () => { state.identityKept = true; redraw(); } });
    box.append(h('div', { class: 'banner warn' },
      h('b', {}, 'Confirm who the agent commits as.'),
      h('p', {}, 'The agent commits as the placeholder Autopilot <autopilot@localhost>. A repository that requires a team account or a real address would reject or mislabel these commits, and the first pushed branch would already carry the wrong author.'),
      h('div', { class: 'row' },
        git ? btn({ label: `Use the repository's git author: ${git.name} <${git.email}>`, kind: 'primary', attrs: { 'data-part': 'identity-use-git' }, onclick: () => { draft.identity.name = git.name; draft.identity.email = git.email; persist(); draw(); } }) : null,
        keep),
      git ? null : h('p', { class: 'muted' }, 'The repository has no git user.name and user.email. Set the author in the Agent step, or keep the placeholder.')));
  };
  redraw();
  return box;
}

export function summaryList(draft) {
  const rows = [
    ['Folder', draft.repositoryFolder], ['Base branch', draft.baseBranch], ['Key', draft.key],
    ['Build', draft.buildCommand], ['Test', draft.testCommand],
    ['Writable paths', draft.writablePaths.join(', ')],
    ['Task source', draft.taskSource === 'local' ? 'Local tasks' : `Azure DevOps (${draft.ado.organizationUrl}, ${draft.ado.project})`],
    ['Repository assets', draft.repoAssets || 'none'],
    ['Agent identity', `${draft.identity.name} <${draft.identity.email}>`],
    ['Merging', 'Always by a person'],
  ];
  return h('dl', { class: 'wizard-summary' },
    rows.flatMap(([k, v]) => [h('dt', { class: 'muted' }, k), h('dd', {}, v || '-')]));
}
