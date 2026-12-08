// The repository-assets block of the add-project page and the project settings: the detected files of each group
// with their sizes, the prompt injection warning, and one switch per group. Saves draft.repoAssets.
import { get, post } from './api.js';
import { h, clear } from './dom.js';
import { switchesFor, valueFor, toggle, isEmpty, formatSize, groupSize, toggleFile, missingFiles } from './repoassets-model.js';

/** Reads the detected assets: of a registered project (`projectKey`) or of a folder (`folder`, the add-project page). */
export function loadRepoAssets({ projectKey, folder }) {
  return projectKey
    ? get(`/projects/${encodeURIComponent(projectKey)}/repo-assets`)
    : post('/wizard/repo-assets', { folder });
}

const SWITCH_HINTS = {
  rules: 'Rules and instructions such as CLAUDE.md and AGENTS.md.',
  skills: 'Skills, commands and agents under .claude/. Turning this on also turns on rules.',
  mcp: 'Never applied: MCP servers and settings files can run commands. This switch cannot be turned on.',
};

/** Builds the block into a new element. The draft's repoAssets value loads into the switches and changes with them. */
export function repoAssetsBlock(draft, source) {
  const box = h('div', { class: 'repo-assets', 'aria-live': 'polite' }, h('p', { class: 'muted small' }, 'Looking for repository assets…'));
  loadRepoAssets(source).then(view => drawView(box, draft, view), e => {
    clear(box);
    box.append(h('div', { class: 'banner bad' }, e.message));
  });
  return box;
}

function drawView(box, draft, view) {
  clear(box);
  const empty = isEmpty(view);
  let state = empty ? switchesFor('none') : switchesFor(draft.repoAssets);
  if (empty) draft.repoAssets = 'none';
  const inputs = {};

  const sync = () => {
    for (const [which, input] of Object.entries(inputs)) input.checked = !!state[which];
    draft.repoAssets = valueFor(state);
  };

  box.append(h('div', { class: 'banner warn ra-warning', role: 'note' }, view.warning));
  if (!empty) box.append(h('p', { class: 'ra-none-note muted' }, 'No project rule reaches the agent until you select one: turn on a group below, or tick single files.'));
  const gone = missingFiles(draft.repoAssetFiles, view);
  if (gone.length) box.append(h('div', { class: 'banner warn ra-missing', role: 'note' }, `Selected but not found in the repository: ${gone.join(', ')}.`));
  if (empty) box.append(h('p', { class: 'ra-empty muted' }, 'No repository assets were found: no CLAUDE.md, AGENTS.md, skills, commands, MCP config or settings files. There is nothing to turn on.'));

  for (const group of view.groups) {
    const locked = !!group.locked;
    const input = h('input', {
      type: 'checkbox', role: 'switch', class: 'ra-switch', 'data-switch': group.switch,
      'aria-label': `Let the agent see: ${group.title}`, checked: !!state[group.switch], disabled: locked || empty,
    });
    if (!locked) {
      input.addEventListener('change', () => { state = toggle(state, group.switch, input.checked); sync(); });
      inputs[group.switch] = input;
    }
    const files = group.files || [];
    box.append(h('section', { class: `ra-group${locked ? ' locked' : ''}`, 'data-group': group.group },
      h('div', { class: 'ra-head' },
        h('label', { class: 'ra-toggle' }, input, h('span', { class: 'ra-title' }, group.title)),
        h('span', { class: 'ra-count muted' }, files.length ? `${files.length} file${files.length === 1 ? '' : 's'}, ${formatSize(groupSize(group))}` : 'none found'),
        locked ? h('span', { class: 'badge warn' }, 'locked') : null),
      h('p', { class: 'hint' }, SWITCH_HINTS[group.switch] || ''),
      files.length ? h('ul', { class: 'ra-files' }, files.map(f => fileRow(draft, f, locked || empty)))) : null));
  }
}

/** One candidate file: a tick box that selects it by itself, its path, size and source (the group it was found in). */
function fileRow(draft, f, locked) {
  const input = h('input', {
    type: 'checkbox', class: 'ra-file', 'data-file': f.relativePath, 'aria-label': `Let the agent see the file ${f.relativePath}`,
    checked: (draft.repoAssetFiles || []).includes(f.relativePath), disabled: locked,
  });
  input.addEventListener('change', () => { draft.repoAssetFiles = toggleFile(draft.repoAssetFiles, f.relativePath, input.checked); });
  return h('li', {}, h('label', {}, input, h('code', {}, f.relativePath)),
    h('span', { class: 'ra-size muted' }, formatSize(f.sizeBytes)), f.source ? h('span', { class: 'ra-source muted' }, f.source) : null);
}
