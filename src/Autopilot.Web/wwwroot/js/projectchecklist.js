// The project checklist (task 321), drawn above the Inbox and Tasks pages of a project until no item is open.
// GET /projects/{key}/checklist derives "done" from state that already exists; "Skip" and "Bring back" are stored per project.
import { get, post } from './api.js';
import { h, clear, toast, busy } from './dom.js';
import { btn } from './buttons.js';

const base = key => `/projects/${encodeURIComponent(key)}/checklist`;
const MARK = { done: 'Done', open: 'To do', skipped: 'Skipped' };
const AUTO_MARK = { applied: 'Set', kept: 'Kept', 'needs-person': 'Decide' };
const ITEM_NAME = { conventions: 'Naming', 'repo-assets': 'Repository files', 'style-rule': 'Code style' };

/** The checklist block of a project, or null when there is nothing to show (all items done or skipped, or the read failed). */
export async function projectChecklist(key, {
  read = () => get(base(key)),
  skip = id => post(`${base(key)}/${encodeURIComponent(id)}/skip`),
  restore = id => post(`${base(key)}/${encodeURIComponent(id)}/restore`),
  styleDocument = path => post(`${base(key)}/style-rule/document`, { path }),
  autoAgain = () => post(`/projects/${encodeURIComponent(key)}/auto-setup`),
  autoUndo = () => post(`/projects/${encodeURIComponent(key)}/auto-setup/undo`),
  autoOk = () => post(`/projects/${encodeURIComponent(key)}/auto-setup/ok`),
} = {}) {
  let view;
  try { view = await read(); } catch { return null; }
  if (!view?.visible) return null;
  const block = h('section', { class: 'card onb-checklist', 'data-part': 'project-checklist', 'aria-label': 'Project checklist' });

  const change = async (button, action, id) => {
    await busy(button, async () => {
      try { draw(await action(id)); } catch (e) { toast(e.message, true); }
    });
  };

  // Task 881: point the Style rule item at a code style document the repository already has. The form opens under the row.
  const documentForm = (item, toggle) => {
    const input = h('input', { type: 'text', spellcheck: 'false', autocomplete: 'off', 'data-part': 'checklist-style-path' });
    const error = h('div', { class: 'onb-error', role: 'alert', id: `onb-doc-error-${item.id}`, 'data-part': 'checklist-style-error' });
    error.hidden = true;
    const save = btn({ label: 'Save', kind: 'secondary', attrs: { 'data-part': 'checklist-style-save' } });
    const cancel = btn({ label: 'Cancel', kind: 'text', attrs: { 'data-part': 'checklist-style-cancel' } });
    const form = h('div', { class: 'onb-doc', id: `onb-doc-${item.id}`, 'data-part': 'checklist-style-form' },
      h('label', { class: 'field' }, h('span', { class: 'lbl' }, 'Path in the repository'), input,
        h('p', { class: 'hint' }, 'Relative to the repository root, for example docs/CODE_STYLE.md or .editorconfig.')),
      error, h('div', { class: 'onb-actions' }, save, cancel));
    const close = () => { form.remove(); toggle.setAttribute('aria-expanded', 'false'); toggle.focus?.(); };
    const fail = message => {
      error.textContent = message; error.hidden = false;
      input.setAttribute('aria-invalid', 'true'); input.setAttribute('aria-describedby', error.id); input.focus?.();
    };
    const submit = () => busy(save, async () => {
      error.hidden = true; error.textContent = ''; input.removeAttribute('aria-invalid'); input.removeAttribute('aria-describedby');
      try { draw(await styleDocument(input.value)); block.querySelector('h2')?.focus?.(); } catch (e) { fail(e.message); }
    });
    save.addEventListener('click', submit);
    cancel.addEventListener('click', close);
    input.addEventListener('keydown', e => {
      if (e.key === 'Enter') { e.preventDefault?.(); submit(); } else if (e.key === 'Escape') { e.preventDefault?.(); close(); }
    });
    return { form, input, close };
  };

  const row = item => {
    const actions = h('div', { class: 'onb-actions' });
    let li;
    if (item.state === 'open') {
      if (item.link) actions.append(h('a', { class: 'btn onb-btn', href: item.link, 'data-part': 'checklist-open' }, 'Open'));
      if (item.id === 'style-rule') {
        const toggle = btn({ label: 'Point at a document…', kind: 'secondary', attrs: { 'data-part': 'checklist-style-document', 'aria-expanded': 'false', 'aria-controls': `onb-doc-${item.id}` } });
        let current = null;
        toggle.addEventListener('click', () => {
          if (current?.form.parentNode) { current.close(); return; }
          current = documentForm(item, toggle);
          li.append(current.form);
          toggle.setAttribute('aria-expanded', 'true');
          current.input.focus?.();
        });
        actions.append(toggle);
      }
      const skipButton = h('button', { type: 'button', class: 'onb-btn', 'data-part': 'checklist-skip' }, 'Skip');
      skipButton.addEventListener('click', () => change(skipButton, skip, item.id));
      actions.append(skipButton);
    } else if (item.state === 'skipped') {
      const back = h('button', { type: 'button', class: 'onb-btn', 'data-part': 'checklist-restore' }, 'Bring back');
      back.addEventListener('click', () => change(back, restore, item.id));
      actions.append(back);
    }
    li = h('li', { class: `onb-item ${item.state}`, 'data-id': item.id, 'data-state': item.state },
      h('span', { class: 'onb-mark', 'data-part': 'checklist-mark' }, MARK[item.state] ?? item.state),
      h('div', { class: 'onb-text' }, h('b', {}, item.title), h('div', { class: 'muted small' }, item.detail)),
      actions);
    return li;
  };

  // ADR 0105: what the auto setup set when the project was added, and why. Undo puts the old values back.
  const autoSummary = auto => {
    const part = h('div', { class: 'onb-auto', 'data-part': 'auto-setup' },
      h('h3', {}, 'Set up automatically from the repository'));
    const list = h('ul', { class: 'onb-list' });
    for (const d of auto.decisions) {
      list.append(h('li', { class: `onb-item ${d.outcome === 'needs-person' ? 'open' : 'done'}`, 'data-id': d.item, 'data-outcome': d.outcome },
        h('span', { class: 'onb-mark' }, AUTO_MARK[d.outcome] ?? d.outcome),
        h('div', { class: 'onb-text' }, h('b', {}, ITEM_NAME[d.item] ?? d.item), h('div', { class: 'muted small' }, `${d.summary} ${d.reason}`))));
    }
    const actions = h('div', { class: 'onb-actions' });
    const act = (label, kind, action, part) => {
      const b = btn({ label, kind, attrs: { 'data-part': part } });
      b.addEventListener('click', () => change(b, action));
      actions.append(b);
    };
    if (!auto.acknowledged) act('OK', 'primary', autoOk, 'auto-setup-ok');
    act('Analyze again', 'secondary', autoAgain, 'auto-setup-again');
    if (auto.decisions.some(d => d.outcome === 'applied')) act('Undo', 'text', autoUndo, 'auto-setup-undo');
    part.append(list, actions);
    return part;
  };

  function draw(next) {
    clear(block);
    if (!next.visible) { block.remove(); return; }
    const left = next.items.filter(i => i.state === 'open').length;
    block.append(h('h2', { tabindex: '-1' }, left ? 'Finish setting up this project' : 'This project is set up'),
      h('p', { class: 'muted small' }, left
        ? `${left} of ${next.items.length} still to do. This list goes away when every item is done or skipped.`
        : 'Nothing is left to do. Press OK to close this summary.'));
    const list = h('ul', { class: 'onb-list' });
    for (const item of next.items) list.append(row(item));
    block.append(list);
    if (next.autoSetup) block.append(autoSummary(next.autoSetup));
  }

  draw(view);
  return block;
}
