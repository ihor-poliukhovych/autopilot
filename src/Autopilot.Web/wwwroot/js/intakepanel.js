// The "GitHub issues" block of a project's Settings (task 625): on/off, repository, labels, how often, the last check.
// Open issues with the labels become tasks in the Inbox; GitHub is only read.
import { get, put, post } from './api.js';
import { h, clear, toast, busy, badge } from './dom.js';
import { formatSyncTime } from './taskedit-lock.js';

export function intakePanel({ url }) {
  const holder = h('section', { class: 'card stack intake-panel', 'data-part': 'intake-github' });

  function draw(view) {
    let labels = [...view.labels];
    const enabled = h('input', { type: 'checkbox', name: 'enabled', checked: view.enabled, 'aria-label': 'Take in GitHub issues' });
    const repo = h('input', { type: 'text', name: 'repository', value: view.repository ?? '', placeholder: 'owner/name', 'aria-label': 'Repository', spellcheck: 'false' });
    const chips = h('span', { class: 'row', 'data-part': 'intake-labels' });
    const addLabel = h('input', { type: 'text', placeholder: '+ label', 'aria-label': 'Add a label', size: 10 });
    let interval = view.intervalMinutes;
    const closeOnMerge = h('input', { type: 'checkbox', name: 'closeOnMerge', checked: view.closeOnMerge });
    const autoQueue = h('select', { name: 'autoQueue', 'aria-label': 'Put triaged tasks into the pool' },
      ...view.autoQueueChoices.map(c => h('option', { value: c, selected: c === view.autoQueue }, c)));
    const choices = h('span', { class: 'row', 'data-part': 'intake-interval' });
    const drawLabels = () => {
      clear(chips);
      for (const l of labels) {
        chips.append(h('span', { class: 'chip', 'data-label': l }, l, ' ',
          h('button', { type: 'button', class: 'sm', 'aria-label': `Remove label ${l}`, onclick: () => { labels = labels.filter(x => x !== l); drawLabels(); } }, '✕')));
      }
      chips.append(addLabel);
    };
    const drawChoices = () => {
      clear(choices);
      for (const m of view.intervalChoices) {
        choices.append(h('button', { type: 'button', class: 'toggle-pill', 'aria-pressed': String(m === interval), 'data-minutes': String(m),
          onclick: () => { interval = m; drawChoices(); } }, m === 60 ? '1 h' : `${m} min`));
      }
      if (!view.intervalChoices.includes(interval)) choices.append(badge(`${interval} min`, ''));
    };
    addLabel.addEventListener('keydown', ev => {
      if (ev.key !== 'Enter' && ev.key !== ',') return;
      ev.preventDefault();
      const v = addLabel.value.trim();
      if (v && !labels.includes(v)) { labels.push(v); drawLabels(); chips.querySelector('input')?.focus(); }
      addLabel.value = '';
    });
    drawLabels(); drawChoices();

    const save = h('button', { type: 'button', class: 'primary sm', 'data-action': 'save-intake' }, 'Save');
    const check = h('button', { type: 'button', class: 'sm', 'data-action': 'check-intake', disabled: !view.enabled || !view.repository }, 'Check now');
    save.addEventListener('click', () => busy(save, async () => {
      const pending = addLabel.value.trim();
      if (pending && !labels.includes(pending)) labels.push(pending);
      try { draw(await put(url, { enabled: enabled.checked, repository: repo.value, labels, intervalMinutes: interval, closeOnMerge: closeOnMerge.checked, autoQueue: autoQueue.value })); toast('Saved.'); }
      catch (e) { toast((e.problems || [e.message]).join(' '), true); }
    }));
    check.addEventListener('click', () => busy(check, async () => {
      try { draw(await post(`${url}/check`, {})); toast('The GitHub intake automation started; see its report in the Inbox.'); } catch (e) { toast(e.message, true); }
    }));

    const last = view.last
      ? h('div', { 'data-part': 'intake-last' }, `${formatSyncTime(view.last.at)} · ${view.last.note}`)
      : h('div', { class: 'muted', 'data-part': 'intake-last' }, 'Not checked yet.');
    clear(holder);
    holder.append(
      h('h3', {}, 'GitHub issues ', badge(view.enabled ? 'On' : 'Off', view.enabled ? 'ok' : '')),
      h('div', { class: 'purpose' }, 'Open issues with these labels become tasks in the Inbox. The automation also triages them; what goes to the pool is set by Auto queue below. GitHub is only read, never written to.'),
      h('label', { class: 'check' }, enabled, ' Take in GitHub issues'),
      h('label', { class: 'model-field' }, h('span', {}, 'Repository'), repo),
      h('div', { class: 'model-field stack' }, h('div', {}, 'Labels (an issue with any of them is taken in)'), chips),
      h('div', { class: 'model-field stack' }, h('div', {}, 'Check every'), choices, h('div', { class: 'muted small' }, 'runs as its own automation (see Automations), also while the pool is stopped')),
      h('label', { class: 'model-field', 'data-part': 'intake-autoqueue' }, h('span', {}, 'Auto queue'), autoQueue),
      h('div', { class: 'muted small' }, 'off: triaged tasks wait in the Inbox. agent-ready: a task triage finds agent-ready joins the end of the pool (with Undo) when the project-level autoQueue is enabled and its risk is within maxRisk. master: the pool master decides, in Autopilot mode only. The run summary names the queued tasks and why others were not.'),
      h('div', { class: 'model-field stack' }, h('div', {}, 'Last check'), last, view.imported ? h('div', { class: 'muted small', 'data-part': 'intake-count' }, `${view.imported} imported in all`) : null),
      h('div', { class: 'model-field stack' }, h('div', {}, 'Reads with'), h('div', { class: 'muted' }, view.readsWith)),
      h('label', { class: 'check' }, closeOnMerge, ' Comment on and close the GitHub issue when its task reaches main'),
      h('div', { class: 'muted small' }, 'Not active yet: the choice is saved, nothing is written to GitHub.'),
      h('div', { class: 'row' }, save, check));
  }

  get(url).then(draw, e => { clear(holder); holder.append(h('div', { class: 'banner bad' }, e.message)); });
  return holder;
}
