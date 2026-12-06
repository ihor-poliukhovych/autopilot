// The three evidence steps of the step by step wizard (task 321): Conventions, Repository assets and Style facts.
// Each shows what the folder says; Conventions and Repository assets are settings with an edit field, Style facts are
// evidence only. None of them needs a server check, and none of them starts an analysis (owner decision of 30 November).
import { post } from './api.js';
import { h, clear, badge } from './dom.js';
import { namingBlock } from './naming.js';
import { repoAssetsBlock } from './repoassets.js';

/** "87% of files" for a share between 0 and 1. */
export const shareText = share => `${Math.round(Math.max(0, Math.min(1, Number(share) || 0)) * 100)}% of files`;

/** The Style facts body: a read of the folder, shown as name, value, share and example files. `read` is replaceable in tests. */
export function styleFactsBlock(folder, { read = f => post('/wizard/style-facts', { folder: f }) } = {}) {
  const box = h('div', { class: 'stack', 'data-part': 'style-facts', 'aria-live': 'polite' }, h('p', { class: 'muted small' }, 'Reading the code style of the repository…'));
  read(folder).then(view => {
    clear(box);
    const facts = view?.facts ?? [];
    if (!facts.length) {
      box.append(h('p', { class: 'muted', 'data-part': 'style-facts-empty' }, 'No code style facts were found: no editor config, lint or format config, type check settings or recurring naming habits. Nothing here needs a decision.'));
      return;
    }
    box.append(h('p', { class: 'muted' }, 'What the repository already does. These are facts to read, not settings: the agent learns them from the repository.'));
    const list = h('ul', { class: 'fact-list' });
    for (const f of facts) {
      list.append(h('li', { class: 'fact', 'data-part': 'style-fact' },
        h('div', {}, h('code', {}, f.name), ' ', badge(f.value, 'info'), ' ', h('span', { class: 'muted small' }, shareText(f.share))),
        f.examplePaths?.length ? h('div', { class: 'muted small ev' }, 'e.g. ', f.examplePaths.map((p, i) => [i ? ', ' : '', h('code', {}, p)])) : null));
    }
    box.append(list);
    if (view.unknown) box.append(h('p', { class: 'muted small', 'data-part': 'style-facts-unknown' }, `${view.unknown} more ${view.unknown === 1 ? 'fact' : 'facts'} could not be determined and ${view.unknown === 1 ? 'is' : 'are'} left out.`));
  }, e => {
    clear(box);
    box.append(h('div', { class: 'banner bad' }, e.message));
  });
  return box;
}

/** The evidence steps, after the check steps and before the summary. `ctx` has the draft's naming evidence and onValidity. */
export const FACT_STEPS = [
  {
    id: 'conventions', title: 'Conventions',
    purpose: 'How branches, commits and pull request titles are named. Proposed from the history of the repository; change a template if the proposal is wrong. An empty field uses the default.',
    build: (draft, ctx = {}) => namingBlock(draft, ctx.naming ?? null, { onValidity: ctx.onValidity }),
  },
  {
    id: 'repo-assets', title: 'Repository assets',
    purpose: 'The repository\'s own agent files that were found, and which of them the agent may see. Everything is off by default.',
    build: draft => repoAssetsBlock(draft, { folder: draft.repositoryFolder }),
  },
  {
    id: 'style-facts', title: 'Style facts',
    purpose: 'The code style the repository follows, with the files that show it. Read only; the Knowledge page can turn it into a style rule later.',
    build: draft => styleFactsBlock(draft.repositoryFolder),
  },
];
