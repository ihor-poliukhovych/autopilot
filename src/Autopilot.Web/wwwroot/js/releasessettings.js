// The Releases section of Settings (task 198). It reads GET /releases and saves with PUT /releases, which runs the same
// checks as the settings file. It has its own Save button: it does not use the shared draft of the other sections.
import { get, put } from './api.js';
import { h, clear, toast, busy, badge } from './dom.js';
import { STATES, blankRelease, draftOf, problemsOf, payloadOf, sameDraft } from './releasesmodel.js';

export async function releasesBody(body, key) {
  const url = `/projects/${encodeURIComponent(key)}/releases`;
  let saved = draftOf(await get(url));
  const draft = draftOf(await get(url));
  const rows = h('div', { class: 'stack', 'data-part': 'release-rows' });
  const problems = h('div', { 'aria-live': 'polite', 'data-part': 'release-problems' });
  const save = h('button', { type: 'button', class: 'primary', 'data-part': 'release-save' }, 'Save releases');
  const defaultSelect = h('select', { 'aria-label': 'Release for new tasks', 'data-part': 'release-default' });

  const text = (r, field, label, placeholder, type = 'text') => {
    const input = h('input', { type, class: type === 'text' ? 'mono' : '', 'aria-label': label, placeholder: placeholder || '', spellcheck: 'false', autocomplete: 'off' });
    input.value = r[field] ?? '';
    input.addEventListener('input', () => { r[field] = input.value; refresh(); });
    return h('label', { class: 'field' }, h('span', { class: 'lbl' }, label), input);
  };

  function paintRows() {
    clear(rows);
    draft.items.forEach((r, i) => {
      const state = h('select', { 'aria-label': 'State' }, ...STATES.map(s => h('option', { value: s }, s)));
      state.value = r.state;
      state.addEventListener('change', () => { r.state = state.value; refresh(); });
      rows.append(h('section', { class: 'card stack', 'data-release-row': String(i) },
        h('div', { class: 'row' }, text(r, 'name', 'Name', '7.14'), text(r, 'branch', 'Branch', 'release/7.14'),
          h('label', { class: 'field' }, h('span', { class: 'lbl' }, 'State'), state)),
        h('div', { class: 'row' }, text(r, 'iteration', 'Tracker iteration (optional)', 'Project\\2026\\7.14'),
          text(r, 'start', 'Start (optional)', '', 'date'), text(r, 'end', 'End (optional)', '', 'date')),
        h('div', {}, h('button', { type: 'button', class: 'link', 'data-part': 'release-remove', onclick: () => { draft.items.splice(i, 1); paintRows(); refresh(); } }, 'Remove this release'))));
    });
    if (!draft.items.length) rows.append(h('p', { class: 'muted' }, 'No release yet. Without releases every task is shown and runs build on the base branch.'));
  }

  function paintDefault() {
    clear(defaultSelect);
    defaultSelect.append(h('option', { value: '' }, 'No release'), ...draft.items.map(r => r.name.trim()).filter(Boolean).map(n => h('option', { value: n }, n)));
    defaultSelect.value = draft.defaultForNewTasks ?? '';
  }

  function refresh() {
    const list = problemsOf(draft);
    clear(problems).append(...list.map(p => h('div', { class: 'banner bad' }, p)));
    save.disabled = list.length > 0 || sameDraft(draft, saved);
    paintDefault();
  }

  defaultSelect.addEventListener('change', () => { draft.defaultForNewTasks = defaultSelect.value; refresh(); });
  save.addEventListener('click', () => busy(save, async () => {
    try {
      const view = await put(url, payloadOf(draft));
      saved = draftOf(view);
      toast('Releases saved.');
    } catch (e) { toast((e.problems || [e.message]).join(' '), true); }
    refresh();
  }));

  body.append(h('section', { class: 'card stack' },
    h('div', { class: 'purpose' }, 'The releases of this project. A task belongs to a release by a "release:<name>" label or by its tracker iteration. A run of a task builds on the release\'s branch and its draft pull request targets it. The selector in the header filters the lists. The tool never opens or merges a pull request into the main branch.'),
    h('p', {}, badge('shown only with releases', 'info'), ' The release selector appears once one release is defined.'),
    rows,
    h('div', { class: 'row' }, h('button', { type: 'button', 'data-part': 'release-add', onclick: () => { draft.items.push(blankRelease()); paintRows(); refresh(); } }, 'Add a release'),
      h('label', { class: 'field' }, h('span', { class: 'lbl' }, 'Release for new tasks'), defaultSelect)),
    problems, h('div', {}, save)));
  paintRows();
  refresh();
}
