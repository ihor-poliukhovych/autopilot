// The "Task source (HTTP)" block of a project's Settings (ADR 0261): on/off, where it is, the last check, the tasks taken,
// the claims held, and "Check now". The token is never shown: only the name of the variable that holds it.
import { get, put, post } from './api.js';
import { h, clear, toast, busy, badge } from './dom.js';
import { formatSyncTime } from './taskedit-lock.js';

export function httpIntakePanel({ url }) {
  const holder = h('section', { class: 'card stack intake-panel', 'data-part': 'intake-http' });

  function draw(view) {
    const enabled = h('input', { type: 'checkbox', name: 'enabled', checked: view.enabled, 'aria-label': 'Take tasks from the task source' });
    const field = (name, label, value, placeholder) => h('label', { class: 'model-field' }, h('span', {}, label),
      h('input', { type: 'text', name, value: value ?? '', placeholder, 'aria-label': label, spellcheck: 'false' }));
    const address = field('url', 'Address', view.url, 'http://localhost:8080/api/task-source/v1');
    const project = field('project', 'Project in the source', view.project, 'shop');
    const runner = field('runner', 'This machine (runner)', view.runner, 'desk-1');
    const tokenVar = field('tokenEnvVar', 'Environment variable with the token', view.tokenEnvVar, 'AUTOPILOT_TASKSOURCE_TOKEN');
    const value = el => el.querySelector('input').value;
    const save = h('button', { type: 'button', class: 'bt p', 'data-action': 'save-intake-http' }, 'Save');
    const check = h('button', { type: 'button', class: 'sm', 'data-action': 'check-intake-http', disabled: !view.enabled }, 'Check now');
    save.addEventListener('click', () => busy(save, async () => {
      try {
        draw(await put(url, { enabled: enabled.checked, url: value(address), project: value(project), runner: value(runner), tokenEnvVar: value(tokenVar) }));
        toast('Saved.');
      } catch (e) { toast((e.problems || [e.message]).join(' '), true); }
    }));
    check.addEventListener('click', () => busy(check, async () => {
      try { draw(await post(`${url}/check`, {})); toast('Checked the task source.'); } catch (e) { toast(e.message, true); }
    }));

    const last = view.last
      ? h('div', { 'data-part': 'intake-http-last' }, `${formatSyncTime(view.last.at)} · ${view.last.note}`)
      : h('div', { class: 'muted', 'data-part': 'intake-http-last' }, 'Not checked yet.');
    clear(holder);
    holder.append(
      h('h3', {}, 'Task source (HTTP) ', badge(view.enabled ? 'On' : 'Off', view.enabled ? 'ok' : '')),
      h('div', { class: 'purpose' }, 'Ready tasks of the source are claimed and taken in; several machines can share one list, and only the machine that holds the claim works on a task. Tasks created here are created in the source.'),
      h('label', { class: 'check' }, enabled, ' Take tasks from the task source'),
      address, project, runner, tokenVar,
      h('div', { class: 'muted small' }, view.tokenAvailable ? 'The token is read from that variable (found).' : 'The token is read from that variable (not set in this process). It is never stored or shown.'),
      h('div', { class: 'model-field stack' }, h('div', {}, 'Last check'), last),
      h('div', { class: 'model-field stack', 'data-part': 'intake-http-counts' },
        h('div', {}, `${view.taken} tasks taken in all`), h('div', {}, `${view.claimsHeld} claims held`)),
      h('div', { class: 'row' }, save, check));
  }

  get(url).then(draw, e => { clear(holder); holder.append(h('div', { class: 'banner bad' }, e.message)); });
  return holder;
}
