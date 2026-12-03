import { get, post } from './api.js';
import { h, clear, toast, badge, emptyState, ago } from './dom.js';
import { savedText } from './kb-updates.js';

const base = key => `/projects/${encodeURIComponent(key)}/kb/proposals`;

/** One diff line with its colour class. A new entry has no diff, so its text is shown as added lines. */
export function diffLines(proposal) {
  const text = proposal.diff ?? proposal.content ?? '';
  const added = proposal.kind === 'NewEntry';
  return text.replace(/\r\n/g, '\n').replace(/\n$/, '').split('\n').map(line => {
    let kind = '';
    if (added) kind = 'add';
    else if (line.startsWith('@@')) kind = 'hunk';
    else if (line.startsWith('+') && !line.startsWith('+++')) kind = 'add';
    else if (line.startsWith('-') && !line.startsWith('---')) kind = 'del';
    return h('span', { class: 'ln ' + kind }, (added ? '+' : '') + line);
  });
}

/**
 * The knowledge base proposals waiting for a person, each one as a diff with Accept and Reject, drawn into `view`.
 * `changed()` is called after an accept or reject (an accepted proposal changes the tree).
 */
export async function renderProposals({ view, key, changed }) {
  const list = h('div', { class: 'stack', 'data-part': 'kb-proposals' });

  async function decide(proposal, action) {
    try {
      const result = await post(`${base(key)}/${proposal.id}/${action}`);
      toast(action === 'accept' ? savedText(`Applied ${proposal.targetPath}.`, result?.update) : 'Proposal rejected.');
    } catch (e) { toast(e.message, true); }
    await paint();
    changed?.();
  }

  async function paint() {
    const items = await get(base(key));
    clear(list);
    if (!items.length) {
      list.append(emptyState('Changes to the knowledge base that tasks suggest show up here.', null, 'No pending proposals'));
      return;
    }
    for (const p of items) {
      list.append(h('section', { class: 'card stack kb-proposal', 'data-id': p.id },
        h('div', { class: 'row between' },
          h('strong', {}, p.targetPath),
          h('span', { class: 'row' }, badge(p.kind, 'info'), h('span', { class: 'muted small' }, ago(p.createdAt)))),
        p.reason ? h('p', { class: 'muted small' }, p.reason) : null,
        p.needsRewrite ? h('p', { class: 'small', 'data-part': 'kb-needs-rewrite' }, badge('Needs a rewrite', 'warn'), ' ', p.rewriteReason) : null,
        h('pre', { class: 'kb-diff' }, ...diffLines(p)),
        h('div', { class: 'row between' },
          h('span', { class: 'small' }, 'From ',
            ...p.sourceTaskIds.flatMap((id, i) => [i ? ', ' : '', h('a', { href: `#/p/${encodeURIComponent(key)}/tasks/${encodeURIComponent(id)}` }, `#${id}`)])),
          h('span', { class: 'row' },
            h('button', { type: 'button', class: 'sm', onclick: () => decide(p, 'reject') }, 'Reject'),
            p.needsRewrite ? null : h('button', { type: 'button', class: 'sm primary', onclick: () => decide(p, 'accept') }, 'Accept')))));
    }
  }

  view.append(h('div', { 'data-part': 'kb-proposals-view', role: 'region', 'aria-label': 'Knowledge proposals' }, h('h2', {}, 'Knowledge proposals'), list));
  await paint();
}
