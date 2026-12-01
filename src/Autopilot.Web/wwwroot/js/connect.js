// The single place that offers Azure DevOps. The setup review page and the project settings page both call
// connectAzureDevOps(). In the wizard it is one radio choice (local tasks or Azure DevOps, the detected one
// labelled "detected"); in the settings of a local project it offers "Connect Azure DevOps?".
import { h, clear, badge } from './dom.js';
import { STEPS } from './setupform.js';

export function connectAzureDevOps(draft, { analysis = null, wizard = false, onSourceChange = null } = {}) {
  // The wizard: one choice, local tasks by default (the wizard sets that once after the analysis).
  if (wizard) return STEPS[3].build(draft, { mode: 'new', analysis, onSourceChange });

  const box = h('div', { class: 'stack' });

  const showConnected = () => {
    box.append(
      h('p', {}, badge('Azure DevOps', 'ok'), ' Work items are read from Azure DevOps. Only names of environment variables are stored, never secrets.'),
      STEPS[3].build(draft, { mode: 'edit' }),
      h('div', { class: 'row' }, h('button', { type: 'button', onclick: () => { draft.taskSource = 'local'; draw(); } }, 'Use local tasks instead')));
  };

  const showPrompt = () => {
    box.append(
      h('div', { class: 'banner info' },
        h('b', {}, 'Connect Azure DevOps?'),
        h('p', {}, 'Tasks are local files you write in this tool. Connect Azure DevOps to read work items from there and open draft pull requests.')),
      h('div', { class: 'row' },
        h('button', { type: 'button', class: 'primary', onclick: () => { draft.taskSource = 'azure-devops'; if (onSourceChange) onSourceChange('azure-devops'); else draw(); } }, 'Connect Azure DevOps')));
  };

  const draw = () => { clear(box); if (draft.taskSource === 'azure-devops') showConnected(); else showPrompt(); };
  draw();
  return box;
}
