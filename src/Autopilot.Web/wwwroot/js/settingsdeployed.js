import { get } from './api.js';
import { h, clear } from './dom.js';

/** The last deployed commit the deployed check read per configured environment, and when. Read only; nothing shows without verify.deployedCommitCommand. */
export function settingsDeployedBlock(key) {
  const list = h('div', { class: 'stack', 'aria-live': 'polite' });
  const card = h('section', { class: 'card stack', 'data-settings-deployed': 'true', hidden: true },
    h('h3', {}, 'Deployed commits'),
    h('div', { class: 'purpose' }, 'The commit each environment reported to the deployed check of schedule tick, and when it was read.'),
    list);
  get(`/projects/${encodeURIComponent(key)}/settings/deployed`).then(rows => {
    clear(list);
    if (!Array.isArray(rows) || rows.length === 0) return;
    card.hidden = false;
    for (const r of rows) {
      list.append(h('div', { class: 'row', 'data-deployed-env': r.environment },
        h('strong', {}, r.environment),
        r.commit
          ? h('span', { class: 'mono', title: r.commit }, r.shortCommit || r.commit)
          : h('span', { class: 'muted' }, 'not read yet'),
        r.readAt ? h('span', { class: 'muted' }, 'read ' + new Date(r.readAt).toLocaleString()) : null));
    }
  }, () => { /* the block stays hidden */ });
  return card;
}
