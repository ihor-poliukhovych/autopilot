// The Azure DevOps parts of the "Task source" step that need the server: who the sign-in is and the query presets.
import { post } from './api.js';
import { h, clear, field } from './dom.js';

/** The preset a query text stands for: 'tag' (empty or the tag query), 'assigned' or 'custom'. */
export function presetOf(query, account) {
  const text = (query || '').trim();
  if (!text || (account && text === account.tagQuery)) return 'tag';
  return account && text === account.assignedQuery ? 'assigned' : 'custom';
}

/** True when the project is saved with Azure DevOps and the query on the page is not the saved one. */
export function queryNotSaved(draft, saved) {
  return draft.taskSource === 'azure-devops' && saved?.taskSource === 'azure-devops'
    && (draft.ado?.query || '').trim() !== (saved.ado?.query || '').trim();
}

/**
 * Builds the account line (next to Authentication) and the three query presets. `load()` reads the account again;
 * call it when the sign-in changes.
 */
export function adoQuery(draft) {
  const tag = draft.ado.queryTag || `autopilot-${draft.key}`;
  const who = h('div', { class: 'hint', 'data-part': 'ado-account', 'aria-live': 'polite' });
  let account = null;
  let chosen = null; // the preset the person picked here; until then it follows the query text
  let asked = 0;

  const custom = h('input', { type: 'text', class: 'mono', autocomplete: 'off', spellcheck: 'false', 'aria-label': 'Custom WIQL' });
  custom.value = draft.ado.query || '';
  const customField = field('Query', custom, 'A WIQL query. Empty uses the tag query.');

  const radios = {};
  const labels = {};
  const option = value => {
    const input = h('input', { type: 'radio', name: 'ado-query-preset', value });
    input.addEventListener('change', () => {
      chosen = value;
      if (value === 'tag') draft.ado.query = '';
      else if (value === 'assigned') draft.ado.query = account.assignedQuery;
      else draft.ado.query = custom.value;
      show();
    });
    radios[value] = input;
    labels[value] = h('span', {});
    return h('label', { class: 'radio-line' }, input, labels[value]);
  };
  const presets = h('fieldset', { 'data-part': 'ado-presets' }, h('legend', {}, 'Which work items'),
    option('tag'), option('assigned'), option('custom'));
  const tagHint = h('p', { class: 'hint', 'data-part': 'ado-tag' }, 'Add the tag ', h('code', {}, tag), ' to a work item to give it to the agent.');

  const show = () => {
    const preset = chosen ?? presetOf(draft.ado.query, account);
    for (const [value, input] of Object.entries(radios)) input.checked = value === preset;
    labels.tag.textContent = `Items tagged ${tag}`;
    labels.assigned.textContent = `Items assigned to ${account ? account.displayName : 'the signed-in account'}`;
    labels.custom.textContent = 'Custom WIQL';
    radios.assigned.disabled = !account;
    tagHint.hidden = preset !== 'tag';
    customField.hidden = preset !== 'custom';
  };
  const typed = () => { draft.ado.query = custom.value; chosen = 'custom'; };
  custom.addEventListener('input', typed);
  custom.addEventListener('change', typed);

  const load = async () => {
    const mine = ++asked;
    account = null;
    clear(who);
    if (draft.ado.organizationUrl && draft.ado.project) {
      who.append('Reading the signed-in account…');
      try {
        const found = await post('/wizard/azure-devops/account', draft);
        if (mine !== asked) return;
        account = found;
        clear(who);
        who.append(`Signed in as ${found.displayName}${found.uniqueName ? ` (${found.uniqueName})` : ''}`);
        if (chosen === 'assigned') draft.ado.query = found.assignedQuery;
      } catch (e) {
        if (mine !== asked) return;
        clear(who);
        who.append(`Not signed in: ${e.message}`);
      }
    }
    show();
  };

  show();
  return { tag, account: who, query: h('div', { class: 'stack' }, presets, tagHint, customField), load };
}
