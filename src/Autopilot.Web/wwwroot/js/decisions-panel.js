import { get, post, put, del } from './api.js';
import { h, clear, toast, emptyState, ask, badge, busy } from './dom.js';
import { renderMarkdown } from './taskedit-editor.js';
import { savedText, pendingBadge } from './kb-updates.js';
import {
  recordHref, recordPath, ADR_FOLDER, missingHeadings, statusTone, statusText, linkRecords, fileOfAddress,
  supersedeChoices, defaultReplacement, withoutTitle,
} from './decisions-model.js';

const api = key => `/projects/${encodeURIComponent(key)}/decisions`;

/**
 * The decision records inside the Knowledge page (task 832): the architecture decision records (markdown files in
 * docs/adr) are the "Decisions" group of the knowledge tree, and this panel draws the right pane for them: the reader with
 * Edit, Supersede and Delete, the editor and the New decision form. It uses the /decisions endpoints. Every change goes to
 * the kb/updates branch and its one draft pull request (ADR 0030); a project without a remote keeps uncommitted files.
 *
 * The Knowledge page owns the tree, the mode and the address; it passes callbacks:
 *   onOpen(file) opens another record, onEdit() and onRead() switch the mode, onDirty(bool) reports unsaved edits,
 *   onChanged(file, { edit }) runs after a save, a supersede or a create (reload, then reopen the record),
 *   onDeleted() runs after a delete, onCancelNew() leaves the New form, mayLeave() asks before dropping unsaved edits.
 */
export function createDecisionPanel({ key, pane, announce, onOpen, onEdit, onRead, onDirty, onChanged, onDeleted, onCancelNew, mayLeave }) {
  const state = { items: [], pending: null, pullRequest: false, folder: ADR_FOLDER, exists: true };
  const page = state;
  let drawn = 0;

  function reader(record) {
    const known = new Set(page.items.map(r => r.file));
    const body = h('div', { class: 'kb-body md', 'data-part': 'dec-body' });
    body.innerHTML = renderMarkdown(linkRecords(withoutTitle(record.markdown), key, known));
    body.querySelectorAll?.('a[href^="#/"]').forEach(a => a.removeAttribute('target'));
    body.addEventListener('click', ev => {
      const a = ev.target?.closest?.('a');
      const file = a && fileOfAddress(key, a.getAttribute('href'));
      if (file) { ev.preventDefault(); onOpen(file); }
    });
    const canSupersede = record.statusKind !== 'superseded' && supersedeChoices(page.items, record.file).length > 0;
    const actions = [
      h('button', { type: 'button', class: 'bt', 'data-part': 'dec-edit', onclick: () => onEdit() }, 'Edit'),
      h('button', { type: 'button', class: 'bt', 'data-part': 'dec-supersede', disabled: !canSupersede, title: canSupersede ? '' : 'There is no other active record to replace it', onclick: ev => supersede(record, ev.currentTarget) }, 'Supersede'),
      h('button', { type: 'button', class: 'bt dz', 'data-part': 'dec-delete', onclick: ev => remove(record, ev.currentTarget) }, 'Delete'),
    ];
    const links = (title, part, items) => h('div', { class: 'kb-links', 'data-part': part }, h('h3', {}, title),
      items.length ? h('ul', {}, items.map(l => h('li', {}, h('a', { href: recordHref(key, l.file), onclick: ev => { ev.preventDefault(); onOpen(l.file); } }, `${l.number}. ${l.title}`)))) : h('p', { class: 'muted small' }, 'None.'));
    const missing = record.missingHeadings || [];
    return h('article', { class: 'card kb-entry', 'data-part': 'dec-reader', 'data-file': record.file, 'aria-label': `Decision ${record.number}: ${record.title}` },
      h('header', { class: 'kb-entry-head' },
        h('div', { class: 'kb-entry-title' }, h('h1', {}, `${record.number}. ${record.title}`), h('span', { class: 'kb-entry-actions' }, actions)),
        h('div', { class: 'kb-entry-meta' }, badge(statusText(record), statusTone(record.statusKind)), pendingBadge(page.pending, recordPath(record.file)), record.date ? h('span', { class: 'muted small' }, record.date) : null,
          h('code', { class: 'kb-path' }, recordPath(record.file)))),
      missing.length ? h('p', { class: 'banner warn small', 'data-part': 'dec-missing' }, `Missing sections: ${missing.join(', ')}.`) : null,
      body,
      h('footer', { class: 'kb-entry-links' }, links('Links to', 'dec-links-to', record.linksTo || []), links('Linked from', 'dec-linked-from', record.linkedFrom || [])));
  }

  // ----- edit -----
  function editor(record) {
    const area = h('textarea', { class: 'mono kb-markdown', 'data-part': 'dec-markdown', rows: 24, spellcheck: 'false', 'aria-label': 'Decision text (markdown)' });
    area.value = record.markdown;
    let saved = record.markdown;
    let version = record.version;
    const state = h('span', { class: 'kb-unsaved', 'data-part': 'dec-unsaved', role: 'status' });
    const check = h('p', { class: 'small', 'data-part': 'dec-headings', role: 'status' });
    const error = h('div', { class: 'banner bad kb-edit-error', 'data-part': 'dec-edit-error', role: 'alert' });
    error.hidden = true;
    const refresh = () => {
      const dirty = area.value !== saved;
      state.textContent = dirty ? 'Unsaved changes' : 'No changes';
      state.classList.toggle('dirty', dirty);
      onDirty(dirty);
      const missing = missingHeadings(area.value);
      check.textContent = missing.length ? `Missing sections: ${missing.join(', ')}.` : 'All sections are there: Status, Date, Context, Decision, Consequences.';
      check.classList.toggle('muted', !missing.length);
    };
    area.addEventListener('input', refresh);
    const save = h('button', { type: 'submit', class: 'bt p', 'data-part': 'dec-save' }, 'Save');
    const discard = h('button', { type: 'button', class: 'bt', 'data-part': 'dec-discard', onclick: async () => { if (await mayLeave()) { onDirty(false); onRead(); } } }, 'Discard');
    async function submit(ev) {
      ev?.preventDefault?.();
      error.hidden = true;
      try {
        const result = await busy(save, () => put(`${api(key)}/record`, { file: record.file, markdown: area.value, version }));
        version = result.version; saved = area.value; onDirty(false);
        toast(savedText(`Saved ${record.file}.`, result.update));
        await onChanged(record.file, { edit: false });
        announce.textContent = `Saved ${record.file}`;
      } catch (e) {
        const lines = e.status === 409 ? [e.message, 'Your text is still here: copy it, reload the record and apply it again.'] : (e.problems || [e.message]);
        announce.textContent = `Save failed: ${lines[0]}`;
        error.replaceChildren(...lines.map(l => h('p', {}, l)));
        error.hidden = false;
      }
    }
    const el = h('form', { class: 'card kb-editor', 'data-part': 'dec-editor', novalidate: true, onsubmit: submit, 'aria-label': `Edit decision ${record.number}` },
      h('div', { class: 'kb-editor-bar' }, h('h1', {}, `Edit ${record.number}`), state, h('span', { class: 'kb-entry-actions' }, discard, save)),
      h('p', { class: 'muted small' }, 'An accepted decision is normally not edited after the fact, except for its status. To change the decision, write a new record and supersede this one.'),
      error, check, area);
    refresh();
    onDirty(false);
    return el;
  }

  // ----- new -----
  function newForm() {
    const title = h('input', { name: 'title', 'data-part': 'dec-title', autocomplete: 'off', required: true, 'aria-label': 'Title of the decision', placeholder: 'For example: Use a queue between intake and triage' });
    const error = h('div', { class: 'banner bad', 'data-part': 'dec-new-error', role: 'alert' });
    error.hidden = true;
    const create = h('button', { type: 'submit', class: 'bt p', 'data-part': 'dec-create' }, 'Create decision');
    async function submit(ev) {
      ev?.preventDefault?.();
      error.hidden = true;
      if (!title.value.trim()) { error.textContent = 'The title must not be empty.'; error.hidden = false; title.focus(); return; }
      try {
        const record = await busy(create, () => post(`${api(key)}/record`, { title: title.value }));
        toast(savedText(`Created ${record.file}.`, record.update));
        await onChanged(record.file, { edit: true });
        announce.textContent = `Created ${record.file}`;
      } catch (e) {
        error.replaceChildren(...(e.problems || [e.message]).map(l => h('p', {}, l)));
        error.hidden = false;
      }
    }
    return h('form', { class: 'card kb-editor', 'data-part': 'dec-new-form', novalidate: true, onsubmit: submit, 'aria-label': 'New decision' },
      h('div', { class: 'kb-editor-bar' }, h('h1', {}, 'New decision'), h('span', { class: 'kb-entry-actions' },
        h('button', { type: 'button', class: 'bt', 'data-part': 'dec-new-cancel', onclick: () => onCancelNew() }, 'Cancel'), create)),
      h('p', { class: 'small' }, `The next number is taken, the file is made from ${page.folder}/template.md with the status proposed and today's date, and it opens in the editor.`),
      error,
      h('label', { class: 'kb-field' }, h('span', { class: 'lbl' }, 'Title'), title));
  }

  // ----- supersede and delete -----
  async function supersede(record, button) {
    const choices = supersedeChoices(page.items, record.file);
    const pick = h('select', { 'data-part': 'dec-supersede-pick', 'aria-label': 'The decision that replaces this one' },
      choices.map(r => h('option', { value: r.number }, `${r.number}. ${r.title}`)));
    const first = defaultReplacement(choices, record.file);
    if (first) pick.value = first.number;
    const ok = await ask({
      title: 'Supersede this decision?',
      body: [
        h('p', {}, h('strong', {}, `${record.number}. ${record.title}`), ' will get the status ', h('code', {}, 'superseded by NNNN'), ' with the number you pick.'),
        h('label', { class: 'kb-field' }, h('span', { class: 'lbl' }, 'Replaced by'), pick),
        h('p', { class: 'muted small' }, 'If the new decision is still proposed it becomes accepted. Both files change; nothing is committed.'),
      ],
      confirm: 'Supersede',
    });
    if (!ok) return;
    if (button) button.disabled = true;
    let superseded = null;
    try {
      superseded = await post(`${api(key)}/supersede`, { file: record.file, by: pick.value, version: record.version });
    } catch (e) {
      if (button) button.disabled = false;
      announce.textContent = `Supersede failed: ${e.message}`;
      toast(e.message, true);
      return;
    }
    toast(savedText(`${record.number} is superseded by ${pick.value}.`, superseded?.update));
    await onChanged(record.file, { edit: false });
  }

  // Asks first, says that records are normally superseded, and lists the records that link to this one.
  async function remove(record, button) {
    const links = record.linkedFrom || [];
    const ok = await ask({
      title: 'Delete this decision?',
      body: [
        h('p', {}, 'Decisions are normally superseded, not deleted: a deleted record leaves no trace of why the project went the way it did. Supersede it instead unless it was a mistake.'),
        h('p', {}, 'Delete ', h('strong', {}, `${record.number}. ${record.title}`), ' (', h('code', {}, record.file), ')? The file is removed from the working copy; nothing is committed.'),
        links.length
          ? h('div', { class: 'kb-delete-links', 'data-part': 'dec-delete-links' },
            h('p', {}, links.length === 1 ? 'One decision links to it and its link will break:' : `${links.length} decisions link to it and their links will break:`),
            h('ul', {}, links.map(l => h('li', {}, `${l.number}. ${l.title}`))))
          : h('p', { class: 'muted small', 'data-part': 'dec-delete-links' }, 'No other decision links to it.'),
      ],
      confirm: 'Delete', danger: true,
    });
    if (!ok) return;
    if (button) button.disabled = true;
    let deleted = null;
    try {
      deleted = await del(`${api(key)}/record?file=${encodeURIComponent(record.file)}&version=${encodeURIComponent(record.version ?? '')}`);
    } catch (e) {
      if (button) button.disabled = false;
      announce.textContent = `Delete failed: ${e.message}`;
      toast(e.message, true);
      return;
    }
    toast(savedText(`Deleted ${record.file}.`, deleted?.update));
    await onDeleted();
    announce.textContent = `Deleted ${record.file}`;
  }


  /** Reads the list of records (status, number, date) from the server. */
  async function load() {
    try {
      const data = await get(api(key));
      state.items = data.items || [];
      state.pending = data.pending || null;
      state.pullRequest = data.pullRequest === true;
      state.folder = data.path || ADR_FOLDER;
      state.exists = data.exists !== false;
    } catch {
      state.items = []; state.pending = null; // the tree still lists the files; they just have no status chip
    }
  }

  /** Draws the record in the pane: the reader, or the editor when `edit` is true. */
  async function show(file, { edit = false, current = null } = {}) {
    const mine = ++drawn;
    let record;
    try {
      record = await get(`${api(key)}/record?file=${encodeURIComponent(file)}`);
    } catch (e) {
      if (mine !== drawn || (current && !current())) return;
      clear(pane).append(h('div', { class: 'card' }, emptyState(e.message, null, 'Cannot open this decision', { icon: false })));
      announce.textContent = 'Cannot open this decision';
      return;
    }
    if (mine !== drawn || (current && !current())) return;
    if (edit) {
      clear(pane).append(editor(record));
      announce.textContent = `Editing ${record.title}`;
      return;
    }
    clear(pane).append(reader(record));
    announce.textContent = `Opened ${record.title}`;
  }

  function showNew() {
    drawn++;
    clear(pane).append(newForm());
    announce.textContent = 'New decision';
  }

  return { state, load, show, showNew };
}
