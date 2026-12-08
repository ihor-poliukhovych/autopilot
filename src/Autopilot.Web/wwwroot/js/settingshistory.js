import { get } from './api.js';
import { h, clear } from './dom.js';
import { btn } from './buttons.js';

/** The git history of the project's settings file: a "Last changed" line and the last 20 commits, each with its diff. Read only. */
export function settingsHistoryBlock(key) {
  const last = h('p', { 'data-history-last': 'true' }, 'Loading...');
  const list = h('div', { class: 'stack', 'aria-live': 'polite' });
  const card = h('section', { class: 'card stack', 'data-settings-history': 'true' },
    h('h3', {}, 'History'),
    h('div', { class: 'purpose' }, 'Every save of autopilot.json is a commit in the workspace\'s own git history. To go back: autopilot workspace restore <commit> --project ' + key + '.'),
    last, list);
  get(`/projects/${encodeURIComponent(key)}/settings/history?limit=20`).then(result => {
    clear(list);
    const commits = result.commits || [];
    if (!result.versioned) {
      list.append(h('div', { class: 'banner bad' }, 'Workspace settings are not versioned: ' + (result.reason || 'unknown reason')));
    }
    if (commits.length === 0) {
      last.textContent = 'No history yet.';
      return;
    }
    last.textContent = `Last changed ${new Date(commits[0].time).toLocaleString()}: ${commits[0].message}`;
    for (const c of commits) {
      const pre = h('pre', { class: 'mono', hidden: true }, c.diff || 'No change to this file.');
      const show = btn({ label: 'Show diff', kind: 'text', onclick: () => { pre.hidden = !pre.hidden; show.textContent = pre.hidden ? 'Show diff' : 'Hide diff'; } });
      list.append(h('div', { class: 'stack', 'data-history-commit': c.shortHash },
        h('div', { class: 'row' }, h('span', { class: 'mono' }, c.shortHash), h('span', { class: 'muted' }, new Date(c.time).toLocaleString()), h('span', {}, c.message), show), pre));
    }
  }, () => { last.textContent = 'The history could not be read.'; });
  return card;
}
