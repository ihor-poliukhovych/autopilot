import { h, clear, badge, put } from './dom.js';

const LOCAL = 'local';
const ADO = 'azure-devops';

/**
 * "Where drafts go" (task 965): the publisher, chosen on its own. The task source never sets it. `savedType()` is the
 * last saved publisher type; the draft's `publisher` is what the person has picked. A type the page does not know is
 * shown read only and kept on save.
 */
export function publisherCard(draft, savedType) {
  const box = h('section', { class: 'card stack', 'data-part': 'publisher' });
  const ado = draft.ado || {};
  const hasConnection = draft.taskSource === ADO || savedType() === ADO;

  function paint() {
    clear(box);
    const saved = savedType();
    const picked = draft.publisher ?? saved;
    const name = 'publisher-' + Math.random().toString(36).slice(2, 8);
    const option = (value, label, hint, { disabled = false, hintId } = {}) => {
      const input = h('input', { type: 'radio', name, value, checked: picked === value, disabled, 'aria-describedby': hintId });
      input.addEventListener('change', () => { draft.publisher = value; paint(); });
      return h('label', { class: 'radio-line' }, input,
        h('span', {}, h('b', {}, label), saved === value ? [' ', badge('saved', 'info')] : null,
          h('div', { class: 'hint', id: hintId }, hint)));
    };
    const adoOption = hasConnection
      ? option(ADO, 'Push drafts as pull requests to Azure DevOps', `Repository ${ado.repository || 'not set'} in ${ado.project || 'not set'}. Code leaves this computer.`)
      : option(ADO, 'Push drafts as pull requests to Azure DevOps', 'Connect Azure DevOps above first: it needs the organization, project and repository.', { disabled: true, hintId: 'publisher-ado-reason' });
    const other = saved !== LOCAL && saved !== ADO
      ? h('label', { class: 'radio-line' }, h('input', { type: 'radio', checked: picked === saved, disabled: true, name: name + '-other' }),
        h('span', {}, h('b', {}, `Other: ${saved} (set in autopilot.json)`)))
      : null;
    put(box,
      h('div', { class: 'purpose' }, 'Where a finished draft goes when the gate passes. Changing the task source does not change this.'),
      h('fieldset', {}, h('legend', {}, 'Where drafts go'),
        option(LOCAL, 'Keep drafts on this computer', 'A local branch and a bundle under .autopilot/. Nothing is pushed.'),
        adoOption, other),
      saved === LOCAL && picked === ADO
        ? h('div', { class: 'banner warn', role: 'status' }, 'Drafts will leave this computer. After you save, every draft that passes the gate is pushed to Azure DevOps as a pull request.')
        : null,
      saved === ADO && picked === ADO && draft.taskSource === LOCAL
        ? h('p', { class: 'hint' }, 'The task source is now local tasks. Drafts still go to Azure DevOps until you pick "Keep drafts on this computer".')
        : null);
  }

  paint();
  return box;
}
