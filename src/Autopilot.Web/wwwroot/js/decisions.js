import { get, post, put, del } from './api.js';
import { h, clear, toast, emptyState, ask, badge, busy } from './dom.js';
import { btn } from './buttons.js';
import { renderMarkdown } from './taskedit-editor.js';
import { savedText, pendingNote, pendingBadge } from './kb-updates.js';
import {
  recordHref, fileFromRest, filterRecords, missingHeadings, statusTone, statusText, linkRecords, fileOfAddress,
  supersedeChoices, defaultReplacement, changedLine, withoutTitle, STATUS_FILTERS,
} from './decisions-model.js';

export { recordHref, fileFromRest };

const api = key => `/projects/${encodeURIComponent(key)}/decisions`;

/**
 * The Decisions page: the architecture decision records (markdown files in adr.path) of the project. The list sits in the
 * 420px left column, the reader in the wide right column; the layout and the phone behaviour are the Knowledge page's.
 * Every change goes to the kb/updates branch and its one draft pull request (ADR 0030); rows that wait show "Pending in PR #N".
 * A project without a remote keeps the changes as uncommitted files and the page lists them.
 */
export async function render(ctx) {
  const { view, key } = ctx;
  const left = h('div', { class: 'app-left stack', 'data-part': 'dec-left', role: 'region', 'aria-label': 'Decision records' });
  const back = h('button', { type: 'button', class: 'bt g kb-back', 'data-part': 'dec-back', 'aria-label': 'Back to the list', onclick: () => showList() }, '‹ Back');
  const pane = h('div', { 'data-part': 'dec-pane' });
  const right = h('div', { class: 'app-right', 'data-part': 'dec-right', role: 'region', 'aria-label': 'Decision record' }, back, pane);
  const announce = h('p', { class: 'sr-only', role: 'status', 'aria-live': 'polite', 'data-part': 'dec-announce' });
  const layout = h('div', { class: 'app-layout kb-layout dec-layout', 'data-page': 'decisions', 'data-screen': 'list' }, left, right, announce);
  view.append(layout);
  const setScreen = screen => layout.setAttribute('data-screen', screen);
  const phone = () => globalThis.matchMedia?.('(max-width: 640px)').matches === true;

  // mode: 'read', 'edit' (the selected record) or 'new' (the title form).
  const page = { selected: fileFromRest(ctx.rest), items: [], changed: null, pending: null, pullRequest: false, folder: 'docs/adr', exists: true, mode: 'read', dirty: false, q: '', status: '' };
  if (page.selected) setScreen('entry');

  const showList = () => { setScreen('list'); search.focus?.(); };
  const showEntry = () => { setScreen('entry'); if (phone()) back.focus?.(); };

  // ----- left column: the list -----
  const count = h('span', { class: 'muted small', 'data-part': 'dec-count' });
  // #859: creating is a real second choice, so outlined at the right of the panel title, not a blue pill by the count.
  const newBtn = btn({ label: 'New decision', icon: 'plus', attrs: { 'data-part': 'dec-new' }, onclick: () => startNew() });
  const search = h('input', { type: 'search', class: 'kb-search-input', 'data-part': 'dec-search', placeholder: 'Search number, title or status', 'aria-label': 'Search decisions', autocomplete: 'off' });
  const filter = h('select', { 'data-part': 'dec-status', 'aria-label': 'Filter by status' }, STATUS_FILTERS.map(([v, l]) => h('option', { value: v }, l)));
  const listBox = h('div', { 'data-part': 'dec-list' });
  search.addEventListener('input', () => { page.q = search.value; paintList(); });
  filter.addEventListener('change', () => { page.status = filter.value; paintList(); });
  const changedBox = h('section', { class: 'card dec-changes', 'data-part': 'dec-changes', 'aria-label': 'Changes waiting for a merge' });
  left.append(
    h('section', { class: 'card kb-tree-card' },
      h('div', { class: 'kb-head' }, h('h2', {}, 'Decisions'), count, h('span', { class: 'kb-head-actions' }, newBtn)),
      h('div', { class: 'dec-filters' }, search, filter),
      listBox),
    changedBox);

  function paintList() {
    count.textContent = `${page.items.length} ${page.items.length === 1 ? 'record' : 'records'}`;
    clear(listBox);
    if (!page.items.length) {
      listBox.append(emptyState(`Decision records are markdown files named 0001-title.md in ${page.folder}. Create the first one with "New decision" above.`, null, 'No decisions yet', { icon: false }));
      return;
    }
    const shown = filterRecords(page.items, { q: page.q, status: page.status });
    if (!shown.length) { listBox.append(h('p', { class: 'muted small dec-none' }, 'No decision matches the search.')); return; }
    listBox.append(h('ul', { class: 'dec-rows' }, shown.map(r => h('li', {},
      h('button', {
        type: 'button', class: 'dec-row' + (r.file === page.selected ? ' selected' : ''), 'data-part': 'dec-row', 'data-file': r.file,
        'aria-current': r.file === page.selected ? 'true' : 'false', onclick: () => select(r.file),
      },
      h('span', { class: 'dec-num mono' }, r.number),
      h('span', { class: 'dec-title' }, r.title),
      h('span', { class: 'dec-meta' }, badge(statusText(r), statusTone(r.statusKind)), pendingBadge(page.pending, `${page.folder}/${r.file}`), r.date ? h('span', { class: 'muted small' }, r.date) : null))))));
  }

  // What waits for a merge: the pull request with its files, or, without a remote, the uncommitted files of the folder.
  function paintChanged() {
    clear(changedBox);
    if (page.pullRequest) {
      changedBox.append(h('h2', {}, 'Pull request'),
        h('p', { class: 'small' }, `Changes to ${page.folder} are committed to one branch and collected in one draft pull request. A person merges it; the page never merges. Agent runs read the merged files.`));
      changedBox.append(pendingNote(page.pending) || h('p', { class: 'muted small', 'data-part': 'dec-changes-none' }, 'Nothing waits for a merge.'));
      return;
    }
    changedBox.append(h('h2', {}, 'Not committed'),
      h('p', { class: 'small' }, `This project has no remote to open a pull request on. Changes are saved as files in ${page.folder} and stay uncommitted in the project folder: commit them yourself. Agent runs read the committed files.`));
    if (page.changed === null) changedBox.append(h('p', { class: 'muted small', 'data-part': 'dec-changes-unknown' }, 'The changed files cannot be read (the folder is not a git repository).'));
    else if (!page.changed.length) changedBox.append(h('p', { class: 'muted small', 'data-part': 'dec-changes-none' }, 'No file in this folder differs from the last commit.'));
    else changedBox.append(h('ul', { class: 'dec-changed mono small', 'data-part': 'dec-changed' }, page.changed.map(c => h('li', {}, changedLine(c)))));
  }

  async function loadList() {
    try {
      const data = await get(api(key));
      page.items = data.items || [];
      page.changed = data.changed ?? null;
      page.pending = data.pending || null;
      page.pullRequest = data.pullRequest === true;
      page.folder = data.path || page.folder;
      page.exists = data.exists !== false;
    } catch (e) {
      page.items = []; page.changed = null; page.pending = null;
      toast(e.message, true);
    }
    paintList();
    paintChanged();
  }

  // ----- right column -----
  let drawn = 0;
  async function paintRight() {
    const mine = ++drawn;
    if (page.mode === 'new') { clear(pane).append(newForm()); announce.textContent = 'New decision'; return; }
    if (!page.selected) {
      clear(pane).append(h('div', { class: 'card' }, emptyState('Pick a decision on the left to read it. An accepted decision is not edited: write a new one and supersede the old one.', null, 'No decision open', { icon: false })));
      announce.textContent = 'No decision open';
      return;
    }
    let record;
    try {
      record = await get(`${api(key)}/record?file=${encodeURIComponent(page.selected)}`);
    } catch (e) {
      if (mine !== drawn) return;
      clear(pane).append(h('div', { class: 'card' }, emptyState(e.message, null, 'Cannot open this decision', { icon: false })));
      announce.textContent = 'Cannot open this decision';
      return;
    }
    if (mine !== drawn) return;
    if (page.mode === 'edit') {
      clear(pane).append(editor(record));
      announce.textContent = `Editing ${record.title}`;
      return;
    }
    clear(pane).append(reader(record));
    announce.textContent = `Opened ${record.title}`;
  }

  function reader(record) {
    const known = new Set(page.items.map(r => r.file));
    const body = h('div', { class: 'kb-body md', 'data-part': 'dec-body' });
    body.innerHTML = renderMarkdown(linkRecords(withoutTitle(record.markdown), key, known));
    body.querySelectorAll?.('a[href^="#/"]').forEach(a => a.removeAttribute('target'));
    body.addEventListener('click', ev => {
      const a = ev.target?.closest?.('a');
      const file = a && fileOfAddress(key, a.getAttribute('href'));
      if (file) { ev.preventDefault(); select(file); }
    });
    const canSupersede = record.statusKind !== 'superseded' && supersedeChoices(page.items, record.file).length > 0;
    const actions = [
      h('button', { type: 'button', class: 'bt', 'data-part': 'dec-edit', onclick: () => { page.mode = 'edit'; paintRight(); } }, 'Edit'),
      h('button', { type: 'button', class: 'bt', 'data-part': 'dec-supersede', disabled: !canSupersede, title: canSupersede ? '' : 'There is no other active record to replace it', onclick: ev => supersede(record, ev.currentTarget) }, 'Supersede'),
      h('button', { type: 'button', class: 'bt dz', 'data-part': 'dec-delete', onclick: ev => remove(record, ev.currentTarget) }, 'Delete'),
    ];
    const links = (title, part, items) => h('div', { class: 'kb-links', 'data-part': part }, h('h3', {}, title),
      items.length ? h('ul', {}, items.map(l => h('li', {}, h('a', { href: recordHref(key, l.file), onclick: ev => { ev.preventDefault(); select(l.file); } }, `${l.number}. ${l.title}`)))) : h('p', { class: 'muted small' }, 'None.'));
    const missing = record.missingHeadings || [];
    return h('article', { class: 'card kb-entry', 'data-part': 'dec-reader', 'data-file': record.file, 'aria-label': `Decision ${record.number}: ${record.title}` },
      h('header', { class: 'kb-entry-head' },
        h('div', { class: 'kb-entry-title' }, h('h1', {}, `${record.number}. ${record.title}`), h('span', { class: 'kb-entry-actions' }, actions)),
        h('div', { class: 'kb-entry-meta' }, badge(statusText(record), statusTone(record.statusKind)), record.date ? h('span', { class: 'muted small' }, record.date) : null,
          h('code', { class: 'kb-path' }, `${page.folder}/${record.file}`))),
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
      page.dirty = dirty;
      const missing = missingHeadings(area.value);
      check.textContent = missing.length ? `Missing sections: ${missing.join(', ')}.` : 'All sections are there: Status, Date, Context, Decision, Consequences.';
      check.classList.toggle('muted', !missing.length);
    };
    area.addEventListener('input', refresh);
    const save = h('button', { type: 'submit', class: 'bt p', 'data-part': 'dec-save' }, 'Save');
    const discard = h('button', { type: 'button', class: 'bt', 'data-part': 'dec-discard', onclick: async () => { if (await mayLeave()) { page.mode = 'read'; page.dirty = false; paintRight(); } } }, 'Discard');
    async function submit(ev) {
      ev?.preventDefault?.();
      error.hidden = true;
      try {
        const result = await busy(save, () => put(`${api(key)}/record`, { file: record.file, markdown: area.value, version }));
        version = result.version; saved = area.value; page.dirty = false;
        toast(savedText(`Saved ${record.file}.`, result.update));
        page.mode = 'read';
        await loadList();
        await select(record.file, { force: true });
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
    page.dirty = false;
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
        page.mode = 'edit';
        await loadList();
        await select(record.file, { force: true, keepMode: true });
        announce.textContent = `Created ${record.file}`;
      } catch (e) {
        error.replaceChildren(...(e.problems || [e.message]).map(l => h('p', {}, l)));
        error.hidden = false;
      }
    }
    return h('form', { class: 'card kb-editor', 'data-part': 'dec-new-form', novalidate: true, onsubmit: submit, 'aria-label': 'New decision' },
      h('div', { class: 'kb-editor-bar' }, h('h1', {}, 'New decision'), h('span', { class: 'kb-entry-actions' },
        h('button', { type: 'button', class: 'bt', 'data-part': 'dec-new-cancel', onclick: () => select(page.selected, { force: true }) }, 'Cancel'), create)),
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
    await loadList();
    await select(record.file, { force: true });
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
    await loadList();
    await select(null, { force: true });
    announce.textContent = `Deleted ${record.file}`;
  }

  // Unsaved edits are only dropped when the person says so.
  async function mayLeave() {
    if (!page.dirty) return true;
    const ok = await ask({ title: 'Discard the changes?', body: h('p', {}, 'The edits to this decision are not saved and will be lost.'), confirm: 'Discard', danger: true });
    if (ok) page.dirty = false;
    return ok;
  }

  async function startNew() {
    if (!await mayLeave()) return;
    page.mode = 'new';
    paintList();
    await paintRight();
    showEntry();
  }

  async function select(file, { force = false, keepMode = false } = {}) {
    if (!force && !await mayLeave()) return;
    if (!keepMode) page.mode = 'read';
    page.selected = file;
    paintList();
    try { history.replaceState(null, '', file ? recordHref(key, file) : `#/p/${encodeURIComponent(key)}/decisions`); } catch { /* no history in tests */ }
    await paintRight();
    if (file) showEntry(); else setScreen('list');
    if (file && globalThis.matchMedia?.('(max-width: 900px)').matches) right.scrollIntoView?.({ block: 'start' });
  }

  const beforeUnload = ev => { if (page.dirty) { ev.preventDefault(); ev.returnValue = ''; } };
  globalThis.addEventListener?.('beforeunload', beforeUnload);

  await loadList();
  await paintRight();
  return () => globalThis.removeEventListener?.('beforeunload', beforeUnload);
}
