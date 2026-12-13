// The "Azure DevOps intake" block of a project's Settings (ADR 0175): on/off, how often, auto queue, the last check, Check now.
// The work items of the project's query are imported (read only), triaged and offered to the pool by an automation.
import { get, put, post } from './api.js';
import { h, clear, toast, busy, badge } from './dom.js';
import { btn } from './buttons.js';
import { formatSyncTime } from './taskedit-lock.js';

export function adoIntakePanel({ url }) {
  const holder = h('section', { class: 'card stack intake-panel', 'data-part': 'intake-ado' });

  function draw(view) {
    clear(holder);
    // A view without the intake fields (an older server, a test double) draws nothing and never throws.
    if (!view || typeof view.enabled !== 'boolean') return;
    const enabled = h('input', { type: 'checkbox', name: 'enabled', checked: view.enabled, 'aria-label': 'Take in Azure DevOps work items' });
    const choices = view.autoQueueChoices ?? [];
    const autoQueue = h('select', { name: 'autoQueue', 'aria-label': 'Put triaged tasks into the pool' },
      ...choices.map(c => h('option', { value: c, selected: c === view.autoQueue }, c)));
    let interval = view.intervalMinutes;
    const intervalChoices = view.intervalChoices ?? [];
    const row = h('span', { class: 'row', 'data-part': 'intake-interval' });
    const drawChoices = () => {
      clear(row);
      for (const m of intervalChoices) {
        row.append(h('button', { type: 'button', class: 'toggle-pill', 'aria-pressed': String(m === interval), 'data-minutes': String(m),
          onclick: () => { interval = m; drawChoices(); } }, m === 60 ? '1 h' : `${m} min`));
      }
      if (interval && !intervalChoices.includes(interval)) row.append(badge(`${interval} min`, ''));
    };
    drawChoices();

    const save = btn({ label: 'Save', kind: 'primary', attrs: { 'data-action': 'save-ado-intake' } });
    const check = btn({ label: 'Check now', attrs: { 'data-action': 'check-ado-intake' }, disabled: !view.enabled });
    save.addEventListener('click', () => busy(save, async () => {
      try { draw(await put(url, { enabled: enabled.checked, intervalMinutes: interval, autoQueue: autoQueue.value || null })); toast('Saved.'); }
      catch (e) { toast((e.problems || [e.message]).join(' '), true); }
    }));
    check.addEventListener('click', () => busy(check, async () => {
      try { draw(await post(`${url}/check`, {})); toast('The Azure DevOps intake automation started; see its report on the Automations page.'); } catch (e) { toast(e.message, true); }
    }));

    const last = view.last
      ? h('div', { 'data-part': 'intake-last' }, `${formatSyncTime(view.last.at)} · ${view.lastState ? view.lastState + ' · ' : ''}${view.last.note}`)
      : h('div', { class: 'muted', 'data-part': 'intake-last' }, 'Not checked yet.');
    holder.append(
      h('h3', {}, 'Azure DevOps intake ', badge(view.enabled ? 'On' : 'Off', view.enabled ? 'ok' : '')),
      h('div', { class: 'purpose' }, 'New work items of the saved query are imported and triaged on a schedule; what goes to the pool is set by Auto queue below. Azure DevOps is only read, apart from the triage notes triage already writes.'),
      h('label', { class: 'check' }, enabled, ' Take in Azure DevOps work items'),
      h('div', { class: 'model-field stack' }, h('div', {}, 'Check every'), row, h('div', { class: 'muted small' }, 'runs as its own automation (see Automations), also while the pool is stopped')),
      h('label', { class: 'model-field', 'data-part': 'intake-autoqueue', hidden: !choices.length }, h('span', {}, 'Auto queue'), autoQueue),
      h('div', { class: 'muted small' }, 'off: triaged tasks wait in the Inbox. agent-ready: a task triage finds agent-ready joins the end of the pool (with Undo) when the project-level autoQueue is enabled and its risk is within maxRisk. master: the pool master decides, in Autopilot mode only. A failed run, for example a failed sign-in, is shown in the Inbox with its error and changes no task.'),
      h('div', { class: 'model-field stack' }, h('div', {}, 'Last check'), last),
      h('div', { class: 'row' }, save, check));
  }

  get(url).then(draw, e => { clear(holder); holder.append(h('div', { class: 'banner bad' }, e.message)); });
  return holder;
}
