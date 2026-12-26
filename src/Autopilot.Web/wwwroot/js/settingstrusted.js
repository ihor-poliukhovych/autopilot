import { get, post, del } from './api.js';
import { h, clear } from './dom.js';

/** ADR 0275: the sites a person trusts for links in tasks. Only a person writes this list (here and in the Inbox answer). */
export function settingsTrustedSitesBlock(key) {
  const base = `/projects/${encodeURIComponent(key)}/settings/trusted-sites`;
  const list = h('div', { class: 'stack', 'aria-live': 'polite' });
  const problem = h('div', { class: 'hint' });
  const input = h('input', { type: 'text', placeholder: 'example.com', 'aria-label': 'Site to trust', 'data-trusted-input': 'true' });

  const paint = hosts => {
    clear(list);
    if (!Array.isArray(hosts) || hosts.length === 0) {
      list.append(h('div', { class: 'muted' }, 'No trusted sites yet. Autopilot asks in the Inbox before it opens a link.'));
      return;
    }
    for (const host of hosts) {
      list.append(h('div', { class: 'row', 'data-trusted-host': host },
        h('strong', { class: 'mono' }, host),
        h('button', { type: 'button', class: 'btn', onclick: () => run(del(`${base}/${encodeURIComponent(host)}`)) }, 'Remove')));
    }
  };
  const run = promise => {
    problem.textContent = '';
    promise.then(paint, e => { problem.textContent = e?.message || 'Could not change the list.'; });
  };

  get(base).then(paint, () => { problem.textContent = 'Could not read the list.'; });
  return h('section', { class: 'card stack', 'data-settings-trusted-sites': 'true' },
    h('h3', {}, 'Trusted sites'),
    h('div', { class: 'purpose' }, 'Autopilot opens a link in a task before triage only when its exact site is listed here. A subdomain is a different site.'),
    list,
    h('div', { class: 'row' }, input,
      h('button', { type: 'button', class: 'btn', onclick: () => { const host = input.value.trim(); if (host) { run(post(base, { host })); input.value = ''; } } }, 'Add')),
    problem);
}
