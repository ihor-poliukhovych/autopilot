import { get, post, put } from './api.js';
import { h, ask, busy, emptyState } from './dom.js';
import { btn } from './buttons.js';
import { KIND_ORDER, kindLabel } from './knowledge-tree.js';

/** The folder new entries go to; the server only writes inside it. */
export const KB_FOLDER = 'docs/knowledge';

/** Entries outside the knowledge folder (decision records in docs/adr) are read only on this page. */
export const isEditable = path => typeof path === 'string' && (path.startsWith(KB_FOLDER + '/') || isHomePath(path));

/** An entry of the workspace home folder (the Workspace group): saved straight to its file, with no pull request. */
export const isHomePath = path => typeof path === 'string' && path.startsWith('home/');

/** A file name from a title: lower case words joined by dashes, ".md" at the end. */
export function slugPath(title, folder = '') {
  const slug = String(title ?? '').toLowerCase().normalize('NFKD').replace(/[̀-ͯ]/g, '')
    .replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '').slice(0, 60);
  return `${KB_FOLDER}/${folder ? folder + '/' : ''}${slug || 'new-entry'}.md`;
}

const list = text => String(text ?? '').split(',').map(s => s.trim()).filter(Boolean);

/** The request body of POST/PUT /kb/entry from the form values. */
export function toBody(values, version) {
  return {
    path: values.path.trim(), title: values.title.trim(), kind: values.kind, tags: list(values.tags),
    status: values.status.trim() || null, updated: values.updated || null, reviewed: values.reviewed || null,
    sources: list(values.sources), always: !!values.always, roles: list(values.roles), markdown: values.markdown,
    version: version ?? null,
  };
}

/**
 * Edit mode for one entry, or a new entry when `entry` is null: the front matter fields, a markdown text area,
 * Save and Discard, and a line that says whether there are unsaved changes.
 * onSaved(savedEntry) after a save, onClose() after Discard, onDirty(bool) when the unsaved state flips.
 * The element has isDirty().
 */
export function renderEditor({ entry, key, onSaved, onClose, onDirty, onError, preset = null, saveLabel = null }) {
  const isNew = !entry;
  const start = {
    path: entry?.path ?? '', title: entry?.title ?? '', kind: entry?.kind ?? preset?.kind ?? 'note', tags: (entry?.tags ?? []).join(', '),
    status: entry?.status ?? '', updated: entry?.updated ?? '', reviewed: entry?.reviewed ?? '',
    sources: (entry?.sources ?? []).join(', '), always: !!entry?.always, roles: (entry?.roles ?? []).join(', '), markdown: entry?.markdown ?? '',
  };
  let saved = JSON.stringify(start);
  let version = entry?.version ?? null;
  let pathTouched = !isNew;

  const input = (name, attrs = {}) => {
    const el = h('input', { name, 'data-field': name, autocomplete: 'off', ...attrs });
    el.value = start[name];
    return el;
  };
  const f = {
    path: input('path', { class: 'mono', spellcheck: 'false', 'aria-describedby': 'kb-path-hint' }),
    title: input('title', { required: true }),
    kind: h('select', { name: 'kind', 'data-field': 'kind' }, KIND_ORDER.map(k => h('option', { value: k }, kindLabel(k)))),
    tags: input('tags', { placeholder: 'comma separated' }),
    status: input('status', { placeholder: 'for example active' }),
    updated: input('updated', { type: 'date' }),
    reviewed: input('reviewed', { type: 'date' }),
    sources: input('sources', { placeholder: 'task ids, comma separated' }),
    roles: input('roles', { placeholder: 'comma separated' }),
    always: h('input', { type: 'checkbox', name: 'always', 'data-field': 'always' }),
    markdown: h('textarea', { name: 'markdown', 'data-field': 'markdown', class: 'mono kb-markdown', rows: 18, spellcheck: 'false', 'aria-label': 'Entry text (markdown)' }),
  };
  f.kind.value = start.kind;
  f.always.checked = start.always;
  f.markdown.value = start.markdown;
  if (!isNew) { f.path.readOnly = true; f.path.setAttribute('readonly', ''); }

  const values = () => ({
    path: f.path.value, title: f.title.value, kind: f.kind.value, tags: f.tags.value, status: f.status.value, updated: f.updated.value,
    reviewed: f.reviewed.value, sources: f.sources.value, always: f.always.checked, roles: f.roles.value, markdown: f.markdown.value,
  });
  const isDirty = () => JSON.stringify(values()) !== saved;

  const state = h('span', { class: 'kb-unsaved', 'data-part': 'kb-unsaved', role: 'status' });
  const error = h('div', { class: 'banner bad kb-edit-error', 'data-part': 'kb-edit-error', role: 'alert' });
  error.hidden = true;
  let wasDirty = false;
  const refresh = () => {
    const dirty = isDirty();
    state.textContent = dirty ? 'Unsaved changes' : (isNew ? 'Not saved yet' : 'No changes');
    state.classList.toggle('dirty', dirty);
    if (dirty !== wasDirty) { wasDirty = dirty; onDirty?.(dirty); }
  };
  for (const el of Object.values(f)) { el.addEventListener('input', refresh); el.addEventListener('change', refresh); }
  // A new entry's file name follows its title until the path is typed by hand.
  if (isNew) {
    f.title.addEventListener('input', () => { if (!pathTouched) { f.path.value = slugPath(f.title.value, preset?.folder); refresh(); } });
    f.path.addEventListener('input', () => { pathTouched = true; });
    f.path.value = slugPath('', preset?.folder);
    start.path = f.path.value;
    saved = JSON.stringify(start);
  }

  const save = h('button', { type: 'submit', class: 'bt p', 'data-part': 'kb-save' }, saveLabel || (isNew ? 'Create entry' : 'Save'));
  const discard = h('button', { type: 'button', class: 'bt', 'data-part': 'kb-discard', onclick: () => close() }, 'Discard');

  async function close() {
    if (isDirty() && !await ask({ title: 'Discard the changes?', body: h('p', {}, 'The edits to this entry are not saved and will be lost.'), confirm: 'Discard', danger: true })) return;
    onDirty?.(false);
    onClose?.();
  }

  async function submit(ev) {
    ev?.preventDefault?.();
    error.hidden = true;
    if (!f.title.value.trim()) { showError(['The title must not be empty.']); f.title.focus(); return; }
    const body = toBody(values(), version);
    try {
      const result = await busy(save, () => (isNew ? post : put)(`/projects/${encodeURIComponent(key)}/kb/entry`, body));
      version = result?.version ?? version;
      saved = JSON.stringify(values());
      refresh();
      onDirty?.(false);
      onSaved?.(result);
    } catch (e) {
      showError(e.status === 409 && !isNew
        ? [e.message, 'Your text is still here: copy it, reload the entry and apply it again.']
        : (e.problems || [e.message]));
    }
  }
  function showError(lines) {
    onError?.(`Save failed: ${lines[0]}`);
    error.replaceChildren(...lines.map(l => h('p', {}, l)));
    error.hidden = false;
  }

  const field = (label, control, extra) => h('label', { class: 'kb-field' }, h('span', { class: 'lbl' }, label), control, extra || null);
  const el = h('form', { class: 'card kb-editor', 'data-part': 'kb-editor', novalidate: true, onsubmit: submit,
    'aria-label': isNew ? 'New entry' : `Edit entry: ${entry.title || entry.path}` },
    h('div', { class: 'kb-editor-bar' },
      h('h1', {}, isNew ? 'New entry' : 'Edit entry'),
      state,
      h('span', { class: 'kb-entry-actions' }, discard, save)),
    error,
    h('div', { class: 'kb-fields' },
      field('Title', f.title),
      field('Kind', f.kind),
      field('File', f.path, h('span', { class: 'hint', id: 'kb-path-hint' }, isNew ? `Inside ${KB_FOLDER}, ends in .md.` : 'The file of an entry cannot change here.')),
      field('Tags', f.tags),
      field('Status', f.status),
      field('Updated', f.updated),
      field('Reviewed', f.reviewed),
      field('Roles', f.roles),
      field('From tasks', f.sources),
      h('label', { class: 'kb-check' }, f.always, h('span', {}, 'Add this entry to the context of every task'))),
    field('Text (markdown)', f.markdown));
  el.isDirty = isDirty;
  el.save = submit;
  refresh();
  return el;
}

/**
 * "Edit and accept" for one proposal that cannot be applied as written: the current file in a text area (you edit it)
 * beside the proposal (read only, `proposed` is built by the caller). Saving goes through the kb/updates flow.
 * onDone(result) after a save, onClose() after Cancel or Back, onDirty(bool) when the unsaved state flips.
 */
export function renderEditAccept({ key, proposal, sentence, proposed, onDone, onClose, onDirty }) {
  const url = `/projects/${encodeURIComponent(key)}/kb/proposals/${proposal.id}`;
  const box = h('div', { class: 'card kb-editor', 'data-part': 'kb-edit-accept-view' },
    h('p', { class: 'kb-pane-sub', role: 'status' }, h('span', { class: 'te-spinner', 'aria-hidden': 'true' }), ' Opening the proposal…'));

  async function open() {
    let data;
    try { data = await get(`${url}/edit`); } catch (e) {
      box.replaceChildren(emptyState(e.message, null, 'Cannot open the proposal'),
        h('p', { class: 'kb-pane-act' }, btn({ label: 'Back to the queue', attrs: { 'data-part': 'kb-edit-back' }, onclick: () => onClose?.() })));
      return;
    }
    build(data);
  }

  function build(data) {
    const text = h('textarea', { name: 'text', 'data-field': 'text', class: 'mono kb-markdown', rows: 18, spellcheck: 'false', 'aria-label': `Text of ${data.path}` });
    text.value = data.text;
    const state = h('span', { class: 'kb-unsaved', 'data-part': 'kb-unsaved', role: 'status' });
    const error = h('div', { class: 'banner bad kb-edit-error', 'data-part': 'kb-edit-error', role: 'alert' });
    error.hidden = true;
    let wasDirty = false;
    let saving = false;
    const isDirty = () => text.value !== data.text;
    const refresh = () => {
      const dirty = isDirty();
      state.textContent = dirty ? 'Unsaved changes' : 'No changes';
      state.classList.toggle('dirty', dirty);
      if (dirty !== wasDirty) { wasDirty = dirty; onDirty?.(dirty); }
    };
    text.addEventListener('input', refresh);
    const save = h('button', { type: 'submit', class: 'bt p', 'data-part': 'kb-save-accept' }, 'Save and accept');
    const cancel = h('button', { type: 'button', class: 'bt', 'data-part': 'kb-edit-cancel', onclick: () => close() }, 'Cancel');

    async function close() {
      if (saving) return;
      if (isDirty() && !await ask({ title: 'Discard the changes?', body: h('p', {}, 'The edits to this entry are not saved and will be lost.'), confirm: 'Discard', danger: true })) return;
      onDirty?.(false);
      onClose?.();
    }

    async function submit(ev) {
      ev?.preventDefault?.();
      if (saving) return;
      saving = true;
      error.hidden = true;
      cancel.disabled = true; save.disabled = true;
      form.setAttribute('aria-busy', 'true');
      save.replaceChildren(h('span', { class: 'te-spinner', 'aria-hidden': 'true' }), 'Saving to the pull request…');
      try {
        const result = await post(`${url}/edit-accept`, { text: text.value, version: data.version });
        onDirty?.(false);
        onDone?.(result);
      } catch (e) {
        const lines = e.status === 409 ? [e.message, 'Your text is still here: copy it, reopen Edit and accept and apply it again.'] : (e.problems || [e.message]);
        error.replaceChildren(...lines.map(l => h('p', {}, l)));
        error.hidden = false;
        saving = false;
        cancel.disabled = false; save.disabled = false;
        form.removeAttribute('aria-busy');
        save.replaceChildren('Save and accept');
      }
    }

    const sources = proposal.sourceTaskIds || [];
    const why = proposal.conflict ? 'conflicts with the file' : proposal.malformed ? 'the diff is malformed' : 'cannot be applied as written';
    const form = h('form', { class: 'card kb-editor', 'data-part': 'kb-editor', novalidate: true, onsubmit: submit, 'aria-label': 'Edit and accept' },
      h('div', { class: 'kb-editor-bar' },
        h('h1', {}, 'Edit and accept'),
        state,
        h('span', { class: 'kb-entry-actions' }, cancel, save)),
      error,
      h('div', { class: 'kb-prop-meta kb-edit-meta' }, h('b', {}, sentence), h('code', {}, data.path),
        sources.length ? h('span', {}, `from ${sources.map(s => `#${s}`).join(' ')}`) : null, h('span', {}, why)),
      h('div', { class: 'banner info' }, 'Change the current file the way you want it, then save. The text you save is written to the pull request as it is.'),
      h('div', { class: 'kb-merge' },
        h('label', { class: 'kb-field' }, h('span', { class: 'lbl' }, 'Current file (you edit this)'), text),
        h('div', { class: 'kb-field' }, h('span', { class: 'lbl' }, data.malformed ? 'Proposed lines' : 'Proposed change'),
          h('div', { class: 'kb-merge-side kb-merge-proposed', tabindex: '0', 'data-part': 'kb-merge-proposed' }, proposed(data)))));
    box.replaceWith(form);
    refresh();
    text.focus();
  }

  open();
  return box;
}
