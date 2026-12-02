// Feedback button and form. Builds a prefilled GitHub "new issue" page; the server redacts and shows what is sent.
// Error-report mode: the server redacts the details, the person edits that text and must confirm before it is handed on.
import { post } from './api.js';
import { h, clear, field, toast, svgIcon } from './dom.js';

const KINDS = [['bug', 'Bug'], ['idea', 'Idea'], ['question', 'Question'], ['error', 'Error report']];
let dialog = null;

function build() {
  const el = h('dialog', { id: 'feedback-dialog', 'aria-label': 'Send feedback' });
  document.body.append(el);
  return el;
}

function close() { if (dialog) dialog.close(); }

function open() {
  dialog ??= build();
  clear(dialog);
  const kind = h('select', { id: 'feedback-kind' }, KINDS.map(([v, t]) => h('option', { value: v }, t)));
  const title = h('input', { id: 'feedback-title', type: 'text', maxlength: '120', required: true, placeholder: 'Short summary' });
  const text = h('textarea', { id: 'feedback-text', rows: '6', placeholder: 'What happened, or what do you want?' });
  const context = h('input', { id: 'feedback-context', type: 'checkbox', checked: true });
  const details = h('textarea', { id: 'feedback-error-details', rows: '8', placeholder: 'Paste the error message, stack trace or log lines' });
  const redacted = h('textarea', { id: 'feedback-error-redacted', rows: '8', 'aria-label': 'Redacted error report, as it will be handed on' });
  const page = location.hash || '#/';
  const preview = h('pre', { class: 'feedback-preview', hidden: true });
  const error = h('p', { class: 'feedback-error', role: 'alert', hidden: true });
  const send = h('button', { type: 'submit', class: 'primary' }, 'Preview and open GitHub');
  let prepared = null;
  // Error-report state: true while the redacted box is unchanged since the last preview, so Confirm may hand it on.
  let previewed = false;

  const titleField = field('Title', title);
  const textField = field('Description', text);
  const contextField = h('label', { class: 'row' }, context, h('span', {}, `Include the version, the operating system and this page (${page})`));
  const detailsField = field('Error details', details);
  const redactedField = h('div', { class: 'stack', hidden: true },
    h('p', { class: 'hint' }, 'This is the text exactly as it will be handed on, after secrets, e-mail addresses, local paths and host names were replaced. Edit it if you want; any change needs a new preview and confirm.'),
    field('Redacted report', redacted));
  const hint = h('p', { class: 'hint' });

  const isError = () => kind.value === 'error';
  function resetError() {
    previewed = false;
    send.textContent = 'Preview redacted report';
  }
  function showMode() {
    error.hidden = true;
    const err = isError();
    for (const el of [titleField, textField, contextField]) el.hidden = err;
    detailsField.hidden = !err;
    redactedField.hidden = true;
    preview.hidden = true;
    prepared = null;
    if (err) {
      hint.textContent = 'The error details are redacted first. You see the result, can edit it, and nothing is handed on until you press Confirm.';
      resetError();
    } else {
      hint.textContent = 'This opens a prefilled new issue on GitHub in your browser. Nothing is sent from here, and you can edit it there. Secrets, local paths and your user name are removed first.';
      send.textContent = 'Preview and open GitHub';
    }
  }
  kind.addEventListener('change', showMode);
  details.addEventListener('input', () => { redactedField.hidden = true; resetError(); });
  // Editing the redacted text after the preview needs a new preview and confirm.
  redacted.addEventListener('input', () => { if (previewed) resetError(); });

  const form = h('form', { class: 'stack', novalidate: true },
    h('h2', {}, 'Send feedback'),
    hint,
    field('Type', kind),
    titleField, textField, contextField, detailsField, redactedField,
    error, preview,
    h('div', { class: 'row end' }, h('button', { type: 'button', onclick: close }, 'Cancel'), send));

  async function submitError() {
    if (!previewed) {
      // Preview: the first time from the details, later from the edited redacted text.
      const source = redactedField.hidden ? details.value : redacted.value;
      const result = await post('/feedback/error-report/preview', { details: source });
      redacted.value = result.text;
      redactedField.hidden = false;
      previewed = true;
      send.textContent = 'Confirm and hand on';
      return;
    }
    // Explicit confirm: only now is the text handed on (the server redacts it again).
    await post('/feedback/error-report/confirm', { text: redacted.value, confirmed: true });
    toast('Error report confirmed and handed on.');
    close();
  }

  form.addEventListener('submit', async e => {
    e.preventDefault();
    error.hidden = true;
    send.disabled = true;
    try {
      if (isError()) {
        await submitError();
      } else if (!prepared) {
        // First click: show exactly what will be sent.
        prepared = await post('/feedback', { kind: kind.value, title: title.value, description: text.value, includeContext: context.checked, page });
        preview.textContent = prepared.text;
        preview.hidden = false;
        send.textContent = 'Open GitHub';
        for (const control of [kind, title, text, context]) control.addEventListener('input', () => { prepared = null; preview.hidden = true; if (!isError()) send.textContent = 'Preview and open GitHub'; }, { once: true });
      } else {
        window.open(prepared.url, '_blank', 'noopener');
        toast('GitHub opened in a new tab. Review the issue there and submit it.');
        close();
      }
    } catch (err) {
      error.textContent = err.message;
      error.hidden = false;
    } finally { send.disabled = false; }
  });
  showMode();
  dialog.append(form);
  dialog.showModal();
  title.focus();
}

// A link-like button at the end of the header (after the theme button), as in the design.
const BUBBLE = 'M3 3h10a1 1 0 0 1 1 1v6a1 1 0 0 1-1 1H8l-3 2.5V11H3a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1z';
const button = h('button', { id: 'feedback-btn', class: 'hc i feedback-btn', type: 'button', onclick: open, title: 'Report a bug or share an idea', 'aria-label': 'Report a bug or share an idea' }, svgIcon(BUBBLE, 16, 16));
document.getElementById('feedback-slot').replaceWith(button);
