import { get, put } from './api.js';
import { h, clear, ask, busy, emptyState, toast } from './dom.js';
import { btn } from './buttons.js';
import { renderMarkdown } from './taskedit-editor.js';

/** The address of the project skill on the Knowledge page and the target path of its proposals. */
export const SKILL_ROUTE = 'project-skill';

const ABOUT = 'Every agent Autopilot starts for this project gets this text. It is kept with the project settings on this computer, '
  + 'not in the repository, and a save acts from the next agent run.';

/**
 * The project skill in the right pane: read it, or edit it as one markdown text. onDirty(bool) when the unsaved state
 * flips, onSaved() after a save, announce(text) for screen readers.
 */
export async function renderSkill({ view, key, onDirty, onSaved, announce }) {
  const url = `/projects/${encodeURIComponent(key)}/kb/project-skill`;
  const box = h('div', { 'data-part': 'kb-skill' });
  clear(view).append(box);

  function read(data) {
    const text = h('div', { class: 'md', 'data-part': 'kb-skill-text' });
    if (data.exists) text.innerHTML = renderMarkdown(data.text);
    clear(box).append(h('div', { class: 'card kb-pane', role: 'region', 'aria-label': 'Project skill' },
      h('h2', {}, 'Project skill'),
      h('p', { class: 'kb-pane-sub' }, ABOUT),
      data.exists ? text : emptyState('Say who decides what, what was already decided, what needs your confirmation first, known pitfalls and conventions.', null, 'No project skill yet'),
      h('p', { class: 'kb-pane-act' }, btn({
        label: data.exists ? 'Edit' : 'Write the project skill', kind: data.exists ? 'secondary' : 'primary', attrs: { 'data-part': 'kb-skill-edit' }, onclick: () => edit(data),
      }))));
    announce?.('Opened the project skill');
  }

  function edit(data) {
    const start = data.exists ? data.text : data.template;
    const area = h('textarea', { name: 'text', 'data-field': 'text', class: 'mono kb-markdown', rows: 22, spellcheck: 'false', 'aria-label': 'Project skill (markdown)' });
    area.value = start;
    const state = h('span', { class: 'kb-unsaved', 'data-part': 'kb-unsaved', role: 'status' });
    const size = h('span', { class: 'hint', 'data-part': 'kb-skill-size' });
    const error = h('div', { class: 'banner bad kb-edit-error', 'data-part': 'kb-edit-error', role: 'alert' });
    error.hidden = true;
    let wasDirty = false;
    const isDirty = () => area.value !== start;
    const refresh = () => {
      const dirty = isDirty();
      state.textContent = dirty ? 'Unsaved changes' : (data.exists ? 'No changes' : 'Not saved yet');
      state.classList.toggle('dirty', dirty);
      size.textContent = `${area.value.length} of ${data.maxChars} characters. Empty text removes the project skill.`;
      if (dirty !== wasDirty) { wasDirty = dirty; onDirty?.(dirty); }
    };
    area.addEventListener('input', refresh);

    const save = h('button', { type: 'submit', class: 'bt p', 'data-part': 'kb-save' }, 'Save');
    const discard = h('button', { type: 'button', class: 'bt', 'data-part': 'kb-discard', onclick: () => close() }, 'Discard');
    async function close() {
      if (isDirty() && !await ask({ title: 'Discard the changes?', body: h('p', {}, 'The edits to the project skill are not saved and will be lost.'), confirm: 'Discard', danger: true })) return;
      onDirty?.(false);
      read(data);
    }
    async function submit(ev) {
      ev?.preventDefault?.();
      error.hidden = true;
      let saved;
      try {
        saved = await busy(save, () => put(url, { text: area.value, version: data.version }));
      } catch (e) {
        const lines = e.status === 409 ? [e.message, 'Your text is still here: copy it, reload the page and apply it again.'] : (e.problems || [e.message]);
        error.replaceChildren(...lines.map(l => h('p', {}, l)));
        error.hidden = false;
        announce?.(`Save failed: ${lines[0]}`);
        return;
      }
      onDirty?.(false);
      toast(saved.exists ? 'Saved the project skill. The next agent run gets it.' : 'Removed the project skill.');
      read(saved);
      onSaved?.();
      announce?.(saved.exists ? 'Saved the project skill' : 'Removed the project skill');
    }

    clear(box).append(h('form', { class: 'card kb-editor', 'data-part': 'kb-skill-editor', novalidate: true, onsubmit: submit, 'aria-label': 'Edit the project skill' },
      h('div', { class: 'kb-editor-bar' },
        h('h1', {}, 'Project skill'),
        state,
        h('span', { class: 'kb-entry-actions' }, discard, save)),
      error,
      h('p', { class: 'kb-pane-sub' }, ABOUT),
      h('label', { class: 'kb-field' }, h('span', { class: 'lbl' }, 'Text (markdown)'), area, size)));
    refresh();
    announce?.('Editing the project skill');
  }

  try {
    read(await get(url));
  } catch (e) {
    clear(box).append(h('div', { class: 'card kb-pane' }, emptyState(e.message, null, 'Cannot open the project skill')));
  }
}
