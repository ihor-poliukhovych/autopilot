import { get } from './api.js';
import { h, clear } from './dom.js';

/** The last deliveries of the sync.onChange command: event, task, exit code, time and result. */
export function syncLogBlock(key) {
  const list = h('div', { class: 'stack', 'aria-live': 'polite' }, h('div', { class: 'muted' }, 'Loading...'));
  const card = h('section', { class: 'card stack', 'data-sync-log': 'true' },
    h('h3', {}, 'Sync deliveries'),
    h('div', { class: 'purpose' }, 'The last runs of the sync.onChange command. Same list as: autopilot sync log.'),
    list);
  get(`/projects/${encodeURIComponent(key)}/sync/log`).then(entries => {
    clear(list);
    if (!entries || entries.length === 0) { list.append(h('div', { class: 'muted' }, 'No sync deliveries yet.')); return; }
    const head = ['Time', 'Event', 'Task', 'Exit code', 'Result'];
    const table = h('table', {},
      h('thead', {}, h('tr', {}, ...head.map(t => h('th', {}, t)))),
      h('tbody', {}, ...entries.map(e => h('tr', {},
        h('td', {}, new Date(e.time).toLocaleString()),
        h('td', {}, e.event),
        h('td', { style: 'white-space: nowrap' }, (e.displayNumber ?? e.taskNumber) == null ? '-' : `#${e.displayNumber ?? e.taskNumber}`),
        h('td', {}, e.exitCode == null ? '-' : String(e.exitCode)),
        h('td', { title: e.error || '' }, e.result)))));
    list.append(h('div', { style: 'overflow-x: auto' }, table));
  }, () => { clear(list); list.append(h('div', { class: 'muted' }, 'The deliveries could not be read.')); });
  return card;
}
