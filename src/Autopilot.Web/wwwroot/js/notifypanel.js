// The project's webhook: url, events and the name of the secret variable. The secret value is write-only:
// the server never sends it, so the field is always empty and only says whether a secret is set.
import { get, put } from './api.js';
import { h, clear, toast, busy } from './dom.js';

export function notifyPanel({ url }) {
  const holder = h('section', { class: 'card stack notify-panel', 'data-part': 'notifications' });

  function draw(view) {
    const urlInput = h('input', { type: 'url', name: 'url', value: view.url ?? '', placeholder: 'https://example.com/hook', 'aria-label': 'Webhook url' });
    const envInput = h('input', { type: 'text', name: 'secretEnvVar', value: view.secretEnvVar ?? '', placeholder: 'CODEGATE_SECRET', 'aria-label': 'Secret variable name' });
    const secretInput = h('input', { type: 'password', name: 'secret', value: '', autocomplete: 'new-password', placeholder: view.secretSet ? 'A secret is set. Type to replace it.' : 'No secret set', 'aria-label': 'Secret' });
    const boxes = view.allEvents.map(e => h('label', { class: 'check' },
      h('input', { type: 'checkbox', name: 'event', value: e, checked: view.events.includes(e) }), ' ', e));
    const clearSecret = h('button', { type: 'button', class: 'sm', 'data-action': 'clear-secret' }, 'Remove stored secret');
    const save = h('button', { type: 'button', class: 'primary sm', 'data-action': 'save-notifications' }, 'Save');

    const send = (body, button) => busy(button, async () => {
      try { draw(await put(url, body)); toast('Saved.'); } catch (e) { toast(e.message, true); }
    });
    save.addEventListener('click', () => {
      const body = {
        url: urlInput.value, secretEnvVar: envInput.value,
        events: boxes.map(b => b.querySelector('input')).filter(i => i.checked).map(i => i.value),
      };
      if (secretInput.value) body.secret = secretInput.value;
      send(body, save);
    });
    clearSecret.addEventListener('click', () => send({ secret: '' }, clearSecret));

    clear(holder);
    holder.append(
      h('div', { class: 'purpose' }, 'Tell an outside tool when a task is done, failed or needs a person. Off while the url is empty. Url, events and the variable name are saved in autopilot.json; a secret value is never written there.'),
      h('label', { class: 'model-field' }, h('span', {}, 'Url'), urlInput),
      h('fieldset', {}, h('legend', {}, 'Events (none checked means all)'), ...boxes),
      h('label', { class: 'model-field' }, h('span', {}, 'Secret variable name'), envInput),
      h('label', { class: 'model-field' }, h('span', {}, 'Secret (stored in the workspace database)'), secretInput),
      h('p', { class: 'muted small', 'data-part': 'secret-state' },
        view.secretSet ? `A secret is set (${view.secretSource}). Its value is not shown.` : 'No secret is set; deliveries are not signed.'),
      h('div', {}, save, ' ', view.secretSource === 'workspace' ? clearSecret : null));
  }

  get(url).then(draw, e => { clear(holder); holder.append(h('div', { class: 'banner bad' }, e.message)); });
  return holder;
}
