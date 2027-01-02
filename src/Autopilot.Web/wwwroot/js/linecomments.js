import { get, post, put as putRequest, del } from './api.js';
import { h, put, clear, badge, toast } from './dom.js';
import { notifyPending } from './nextbar.js';
import { changeView, lostList } from './diffchange.js';

const base = key => `/projects/${encodeURIComponent(key)}`;

/** The key a comment is filed under on the page: side and number of the line in one file. */
export const lineKey = (file, side, line) => `${file}\u0000${side}\u0000${line}`;

/** The side and number a comment on this diff line uses: removed lines are the old side, the others the new side. */
export function anchorOf(line) {
  return line.kind === 'del' ? { side: 'old', line: line.oldNumber } : { side: 'new', line: line.newNumber };
}

/** The comments that no rework run has taken yet: these are what 'Start rework' sends. */
export const pendingOf = comments => comments.filter(c => !c.reworkJobId);

/**
 * What a saved comment shows as its status: 'run' (locked into a rework run), 'bad' (the mirror failed), 'ok' (on the
 * pull request) or 'local' (not mirrored: another tracker, or a run without a pull request).
 */
export function statusOf(comment) {
  if (comment.reworkJobId) return 'run';
  if (comment.mirrorStatus === 'failed') return 'bad';
  if (comment.mirrorStatus === 'sent') return 'ok';
  return 'local';
}

/** Whether 'Start rework' can be pressed: at least one comment is waiting and no run of the task is in progress. */
export const canStartRework = (comments, busy) => pendingOf(comments).length > 0 && !busy;

/** The "file:line" a comment is shown under. */
export const whereOf = c => `${c.file}:${c.line}`;

/**
 * The 'Changed lines' section, or (layout 'change') the one coloured change of the System diff tab. The app draws it
 * itself: the explainer frame is sandboxed. It reads the run's diff lines once and the comments, mirror and run state
 * again every 10 s; an open editor or dialog is never rebuilt, because a read that arrives meanwhile waits until it is
 * closed. The pending count goes to the next-step bar (notifyPending), which starts the rework.
 *
 * Options (all optional): `layout: 'change'` draws the list of files and one folding box per file; `data` is a diff the
 * caller has read already ({ files }), so no diff-lines read is made; `canComment: false` draws no "+" and no comment
 * under a line (the parts other than the whole branch cannot name a line of the branch); `unchanged: false` offers no
 * unchanged lines (the run has no base commit to read them with); `reload` reads the change again when the branch has moved.
 */
export function changedLines(key, run, options = {}) {
  const layout = options.layout === 'change' ? 'change' : 'section';
  const canComment = options.canComment !== false;
  const root = h('section', { class: layout === 'change' ? 'lc lc-change' : 'lc', 'data-part': 'changed-lines', 'aria-label': layout === 'change' ? 'Change' : 'Changed lines' });
  const taskId = run.workItemId;
  const placed = new Set(); // ids of the comments the current drawing shows under a line
  let diff = null;
  let state = { comments: [], mirror: { enabled: false, pullRequestId: null }, active: null, busy: false };
  let editing = null; // { key } of the line being commented on
  let editingComment = null; // id of the saved comment being edited
  let openEditor = null; // { id, el }: a new drawing takes the same element again, so text that is not saved stays
  let focusAfter = null; // [action, key] of the control that takes the focus after the next drawing
  let stale = false; // a read arrived while an editor was open
  const announce = h('p', { class: 'sr-only', role: 'status', 'data-part': 'lc-status' });
  const show = (...children) => put(clear(root), ...children, announce);
  const say = text => { announce.textContent = text; };
  const stateUrl = () => `${base(key)}/tasks/${encodeURIComponent(taskId)}/rework-state?runId=${encodeURIComponent(run.id)}`;

  const readState = async () => { state = await get(stateUrl()); };

  // The one change is still drawn when its lines cannot be read: the reason with "Try again", and the comments in a list.
  const readDiff = () => {
    if (options.data) return Promise.resolve(options.data);
    const read = get(`${base(key)}/runs/${encodeURIComponent(run.id)}/diff-lines`);
    return layout === 'change' ? read.catch(err => ({ files: [], error: err })) : read;
  };
  const failed = err => h('div', { class: 'banner bad', role: 'alert' }, err.message || 'The changed lines could not be read.',
    ' ', h('button', { type: 'button', class: 'bt g', 'data-action': 'lc-retry', onclick: reload }, 'Try again'));

  const reload = async () => {
    show(h('p', { class: 'muted', 'data-part': 'lc-loading' }, 'Loading the changed lines…'));
    try {
      const [d] = await Promise.all([readDiff(), readState()]);
      diff = d;
      draw();
    } catch (err) { show(failed(err)); }
  };

  const busyEditing = () => editing !== null || editingComment !== null;

  // Opening another editor replaces the open one. When that one holds text that is not saved, it takes the focus and stays.
  const keepsUnsaved = () => {
    const area = busyEditing() && root.contains(openEditor?.el) ? openEditor.el.querySelector('.lc-text') : null;
    const before = state.comments.find(c => c.id === editingComment)?.text ?? '';
    if (!area || area.value === before || !area.value.trim()) return false;
    view.reveal(area); // its file or folder can be folded
    area.focus();
    return true;
  };

  // The 10 s read: it updates the comments, the mirror and the run state, but never an open editor or dialog.
  const refresh = async () => {
    if (!diff) return;
    try {
      const before = JSON.stringify(state);
      await readState();
      if (JSON.stringify(state) === before) return;
      if (busyEditing()) { stale = true; return; }
      draw();
    } catch { /* the next read tries again */ }
  };
  const timer = setInterval(() => {
    if (!root.isConnected) { clearInterval(timer); return; }
    if (globalThis.document && document.hidden) return;
    refresh();
  }, 10000);
  if (timer && typeof timer.unref === 'function') timer.unref();

  const closeEditors = () => {
    editing = null;
    editingComment = openEditor = null;
    if (stale) { stale = false; readState().then(draw).catch(() => draw()); } else draw();
  };

  const upsert = saved => { state = { ...state, comments: state.comments.map(c => c.id === saved.id ? saved : c) }; };

  const saveNew = async (file, side, line, text) => {
    const saved = await post(`${base(key)}/runs/${encodeURIComponent(run.id)}/line-comments`, { file, side, line, text });
    state = { ...state, comments: [...state.comments, saved] };
    focusAfter = ['lc-add', lineKey(file, side, line)];
    say(saved.mirrorStatus === 'failed' ? 'Comment saved. It was not sent to the pull request.' : 'Comment saved.');
    closeEditors();
  };

  const saveEdit = async (comment, text) => {
    upsert(await putRequest(`${base(key)}/line-comments/${encodeURIComponent(comment.id)}`, { text }));
    focusAfter = ['lc-edit', comment.id];
    say('Comment changed.');
    closeEditors();
  };

  const editor = ({ label, initial, onSave, onCancel }) => {
    const area = h('textarea', { class: 'lc-text', rows: 3, placeholder: 'What should change on this line?', 'aria-label': label });
    area.value = initial || '';
    const saveBtn = h('button', { type: 'button', class: 'bt p', 'data-action': 'lc-save', disabled: area.value.trim().length === 0 }, 'Save comment');
    const errorLine = h('p', { class: 'lc-error', role: 'alert', hidden: true });
    const sync = () => { saveBtn.disabled = area.value.trim().length === 0; };
    const doSave = async () => {
      if (saveBtn.disabled) return;
      saveBtn.disabled = true;
      try { await onSave(area.value); }
      catch (err) { errorLine.textContent = err.message || 'The comment was not saved.'; errorLine.hidden = false; sync(); }
    };
    area.addEventListener('input', sync);
    area.addEventListener('keydown', ev => {
      if (ev.key === 'Escape') { ev.preventDefault(); onCancel(); }
      else if (ev.key === 'Enter' && (ev.ctrlKey || ev.metaKey)) { ev.preventDefault(); doSave(); }
    });
    saveBtn.addEventListener('click', doSave);
    setTimeout(() => area.focus(), 0);
    return h('div', { class: 'lc-editor', 'data-part': 'lc-editor' }, area, errorLine,
      h('div', { class: 'lc-actions' },
        h('button', { type: 'button', class: 'bt', 'data-action': 'lc-cancel', onclick: onCancel }, 'Cancel'),
        saveBtn));
  };

  const editorOf = (id, options) => {
    const at = globalThis.document && document.activeElement;
    if (openEditor?.id !== id) openEditor = { id, el: editor(options) };
    else if (at && openEditor.el.contains(at)) setTimeout(() => at.focus(), 0); // moving an element takes its focus
    return openEditor.el;
  };

  const sendAgain = async comment => {
    try {
      const saved = await post(`${base(key)}/line-comments/${encodeURIComponent(comment.id)}/mirror`);
      upsert(saved);
      focusAfter = [statusOf(saved) === 'bad' ? 'lc-resend' : 'lc-edit', comment.id];
      say(saved.mirrorStatus === 'sent' ? `Sent to PR !${saved.pullRequestId}.` : 'Still not sent to the pull request.');
    } catch (err) { toast(err.message || 'The comment was not sent.', true); }
    if (busyEditing()) { stale = true; focusAfter = null; } else draw();
  };

  const remove = async comment => {
    try {
      await del(`${base(key)}/line-comments/${encodeURIComponent(comment.id)}`);
      state = { ...state, comments: state.comments.filter(c => c.id !== comment.id) };
      focusAfter = ['lc-add', lineKey(comment.file, comment.side, comment.line)];
      say('Comment deleted.');
    } catch (err) { toast(err.message || 'The comment was not deleted.', true); }
    draw();
  };

  const card = comment => {
    const status = statusOf(comment);
    if (editingComment === comment.id) {
      return editorOf(comment.id, { label: `Edit the comment on ${whereOf(comment)}`, initial: comment.text, onSave: text => saveEdit(comment, text), onCancel: () => { focusAfter = ['lc-edit', comment.id]; closeEditors(); } });
    }
    const badgeEl = status === 'ok' ? badge(`On PR !${comment.pullRequestId}`, 'ok')
      : status === 'bad' ? badge('Not sent to PR', 'bad')
      : status === 'run' ? badge(`In rework #${comment.reworkJobId}`, 'run') : null;
    return h('div', { class: `lc-card${status === 'bad' ? ' lc-bad' : ''}`, 'data-part': 'lc-comment', 'data-id': comment.id, 'data-status': status },
      h('div', { class: 'lc-head' }, h('b', {}, 'You'), ' ', h('span', { class: 'lc-where' }, whereOf(comment)), ' ', badgeEl),
      h('p', { class: 'lc-body' }, comment.text),
      status === 'bad' && comment.mirrorError ? h('p', { class: 'lc-error', 'data-part': 'lc-reason' }, comment.mirrorError) : null,
      status === 'run' ? null : h('div', { class: 'lc-actions' },
        status === 'bad' ? h('button', { type: 'button', class: 'bt g', 'data-action': 'lc-resend', 'data-key': comment.id, onclick: () => sendAgain(comment) }, 'Send again') : null,
        h('button', { type: 'button', class: 'bt i pico', 'data-action': 'lc-edit', 'data-key': comment.id, title: 'Edit the comment', 'aria-label': 'Edit the comment', onclick: () => { if (keepsUnsaved()) return; editing = openEditor = null; editingComment = comment.id; draw(); } }, '✎'),
        h('button', { type: 'button', class: 'bt g', 'data-action': 'lc-delete', 'data-key': comment.id, onclick: () => remove(comment) }, 'Delete')));
  };

  const touch = () => globalThis.matchMedia?.('(hover: none), (max-width: 640px)').matches === true;
  const selecting = () => String(globalThis.getSelection?.() ?? '') !== '';

  const row = (file, line) => {
    const anchor = anchorOf(line);
    const id = lineKey(file, anchor.side, anchor.line);
    const here = canComment ? state.comments.filter(c => c.file === file && c.side === anchor.side && c.line === anchor.line) : [];
    here.forEach(c => placed.add(c.id));
    const open = canComment && editing && editing.key === id;
    const mark = line.kind === 'add' ? '+' : line.kind === 'del' ? '−' : ' ';
    const plus = canComment ? h('button', { type: 'button', class: 'lc-plus', 'data-action': 'lc-add', 'data-key': id, 'aria-label': `Comment on line ${anchor.line} of ${file}`,
      onclick: () => { if (keepsUnsaved()) return; editingComment = openEditor = null; editing = { key: id }; draw(); } }, '+') : null;
    // Without a mouse the whole line is the target: a tap on it does what its "+" does. Not while an editor is open (the
    // tap only puts the keyboard away) and not while text is selected, also when this tap is what clears the selection.
    let selected = false;
    const tap = layout === 'change' && canComment && !open ? {
      onpointerdown: () => { selected = selecting(); },
      onclick: ev => { if (ev.target !== plus && touch() && !busyEditing() && !selected && !selecting()) plus.click(); },
    } : {};
    return h('div', { class: `lc-row ${line.kind}${open ? ' lc-on' : ''}` },
      h('div', { class: 'lc-line', ...tap },
        h('span', { class: 'lc-add' }, plus),
        h('span', { class: 'lc-no' }, line.oldNumber === null ? '' : String(line.oldNumber)),
        h('span', { class: 'lc-no' }, line.newNumber === null ? '' : String(line.newNumber)),
        h('span', { class: 'lc-mark' }, mark),
        h('code', { class: 'lc-code' }, line.text)),
      ...here.map(card),
      open ? editorOf(id, {
        label: `Comment on line ${anchor.line} of ${file}`,
        onSave: text => saveNew(file, anchor.side, anchor.line, text),
        onCancel: () => { focusAfter = ['lc-add', id]; closeEditors(); },
      }) : null);
  };

  // The count and the mirror state. The blue "Start rework" is on the next-step bar of the panel, on every tab.
  const bar = (words, button = null) => {
    const pending = pendingOf(state.comments).length;
    return h('div', { class: 'lc-bar', 'data-part': 'lc-bar' },
      h('span', { class: 'lc-count' }, h('b', {}, String(pending)), ` ${pending === 1 ? 'comment' : 'comments'} ${words}`),
      state.mirror.enabled ? badge(`Mirrored to PR !${state.mirror.pullRequestId}`, 'ok') : badge('Local only', ''),
      state.active ? badge(`Rework run #${state.active.jobId} · ${state.active.step}`, 'run') : null,
      button);
  };
  const localNote = () => (state.mirror.enabled ? null
    : h('div', { class: 'banner info', 'data-part': 'lc-local-note' }, 'Comments stay here and are not mirrored to the pull request.'));
  const emptyHint = () => (state.comments.length ? null
    : h('p', { class: 'empty', 'data-part': 'lc-empty' }, layout === 'change' && touch() ? 'No comments yet. Tap a line to comment on it.' : 'No comments yet. Hover a line and press +, or Tab to it.'));

  // A drawing replaces every control, so the one that had the focus is found again by its action and key.
  const nameOf = el => JSON.stringify([el.getAttribute('data-action'), el.getAttribute('data-key')]);
  const focused = () => {
    const at = globalThis.document && document.activeElement;
    return at && root.contains(at) && at.getAttribute('data-action') ? nameOf(at) : null;
  };
  const takeFocus = (had = null) => {
    const wanted = focusAfter ? JSON.stringify(focusAfter) : had;
    const target = wanted && [...root.querySelectorAll('[data-action]')].find(b => nameOf(b) === wanted);
    if (target) target.focus({ preventScroll: !focusAfter });
    focusAfter = null;
  };

  const startRework = async trigger => {
    const job = await reworkDialog({ key, taskId, list: pendingOf(state.comments), trigger });
    if (job) { await readState().catch(() => { /* the next 10 s read shows the run */ }); draw(); return; }
    // A 10 s read may have drawn a new button while the dialog was open.
    const again = root.querySelector('[data-action="lc-rework"]');
    if (again) again.focus();
  };

  // The one change: the top bar, the comments no drawn line can hold, the list of files and one folding box per file.
  // Unchanged lines are read from the head commit, so only the whole branch can show them (the other parts use the numbers of their own commits).
  const runUrl = tail => `${base(key)}/runs/${encodeURIComponent(run.id)}/${tail}`;
  // Both reads name the commit the page shows: when the branch has moved, the line numbers here are not its numbers, and the server says 409.
  const atHead = () => (diff.head ? `&head=${encodeURIComponent(diff.head)}` : '');
  const more = layout === 'change' && canComment && options.unchanged !== false ? {
    load: (path, first, last) => get(`${runUrl('diff-context')}?path=${encodeURIComponent(path)}&first=${first}&last=${last}${atHead()}`),
  } : null;
  // Whoever replaces this drawing asks first: unsaved text stays, takes the focus, and a toast says what to do before `then`.
  root.keepsUnsaved = then => { const kept = keepsUnsaved(); if (kept) toast(`Save or cancel your comment first, then ${then}.`); return kept; };
  const reloadChange = () => { if (!root.keepsUnsaved('reload the change')) options.reload(); };
  const moved = err => (err.status === 409 && options.reload ? h('div', { class: 'banner info', role: 'alert', 'data-part': 'lc-moved' }, err.message,
    ' ', h('button', { type: 'button', class: 'bt g', 'data-action': 'lc-reload', onclick: reloadChange }, 'Reload the change')) : null);
  // A very big change lists its files only: the lines of one file are read when it is opened.
  const loadFile = (file, fileKey) => get(`${runUrl('diff-file')}?scope=${encodeURIComponent(options.scope || 'whole')}&path=${encodeURIComponent(file.path)}&occurrence=${encodeURIComponent(fileKey.slice(fileKey.lastIndexOf('#') + 1))}${atHead()}`);
  let lost = lostList([], card, placed);
  const commentsOf = path => (canComment ? state.comments.filter(c => c.file === path) : []);
  const view = changeView(row, placed, { more, loadFile, commentsOf, moved, onLoad: () => lost.refresh() });
  const drawChange = () => {
    const had = focused();
    const files = diff.files || [];
    const rework = h('button', { type: 'button', class: 'bt', 'data-action': 'lc-rework', disabled: !canStartRework(state.comments, state.busy) }, 'Start rework');
    rework.addEventListener('click', () => startRework(rework));
    placed.clear();
    const change = files.length ? view(files, { large: diff.large === true }) : null;
    lost = lostList(canComment ? pendingOf(state.comments) : [], card, placed);
    show(
      bar('not sent yet', rework),
      canComment ? localNote() : h('div', { class: 'banner info', 'data-part': 'lc-scope-note' }, 'Comments are shown and added in Whole branch only: the other parts cannot name the line.'),
      diff.error ? failed(diff.error) : null,
      !change && !diff.error ? h('p', { class: 'empty', 'data-part': 'lc-no-change' }, 'No changes in this scope.') : null,
      canComment && change ? emptyHint() : null,
      lost.element,
      change);
    takeFocus(had);
  };

  const draw = () => {
    notifyPending(taskId, state.busy ? [] : pendingOf(state.comments));
    if (layout === 'change') { drawChange(); return; }
    const files = diff.files || [];
    show(
      h('h4', { class: 'sec' }, 'Changed lines ', h('span', { class: 'c' }, `${files.length} files · +${diff.added} −${diff.removed}`)),
      bar('ready for rework'),
      localNote(),
      emptyHint(),
      ...files.map(f => h('div', { class: 'lc-file', 'data-file': f.path },
        h('div', { class: 'lc-file-head' }, f.path === f.oldPath ? f.path : `${f.oldPath} → ${f.path}`, ' ',
          h('span', { class: 'c' }, `+${f.added} −${f.removed}`)),
        ...f.hunks.map(hunk => h('div', { class: 'lc-hunk' },
          h('div', { class: 'lc-hunk-head' }, hunk.header),
          ...hunk.lines.map(line => row(f.path, line)))))));
    takeFocus();
  };

  reload();
  return root;
}

/**
 * The confirm of "Start rework" (the next-step bar's blue button while line comments wait): the comments it sends,
 * Cancel first. On Start it posts the rework with exactly these comments. A modal dialog: Tab stays inside, Escape cancels
 * and the focus goes back to `trigger`. Resolves to the started job, or null when nothing started.
 */
export function reworkDialog({ key, taskId, list, trigger = null }) {
  const dialog = globalThis.document && document.getElementById('dialog');
  if (!dialog || !list || !list.length) return Promise.resolve(null);
  const ids = list.map(c => c.id);
  return new Promise(resolve => {
    let finished = false;
    const finish = job => {
      if (finished) return;
      finished = true;
      dialog.onkeydown = null;
      try { dialog.close(); } catch { /* already closed */ }
      dialog.removeAttribute('aria-modal');
      dialog.removeAttribute('aria-labelledby');
      if (!job && trigger && trigger.isConnected) trigger.focus();
      resolve(job || null);
    };
    const start = async () => {
      const button = dialog.querySelector('[data-action="lc-confirm-start"]');
      button.disabled = true;
      try {
        const job = await post(`${base(key)}/tasks/${encodeURIComponent(taskId)}/rework`, { confirm: true, commentIds: ids });
        finish(job || { id: null });
      } catch (err) {
        button.disabled = false;
        toast(err.message || 'The rework run did not start.', true);
        finish(null);
      }
    };
    clear(dialog);
    dialog.setAttribute('aria-modal', 'true');
    dialog.setAttribute('aria-labelledby', 'lc-dialog-title');
    dialog.append(
      h('h2', { id: 'lc-dialog-title' }, `Start a rework run for #${taskId}?`),
      h('p', { class: 'muted' }, 'The agent reworks the existing branch and pull request with exactly these comments.'),
      h('ul', { class: 'lc-confirm-list', 'data-part': 'lc-confirm-list' }, list.map(c =>
        h('li', {}, h('span', { class: 'lc-where' }, whereOf(c)), ' ', c.text,
          statusOf(c) === 'ok' ? null : [' ', badge('Not on the PR', 'warn')]))),
      h('div', { class: 'row end' },
        h('button', { type: 'button', class: 'bt', 'data-action': 'lc-confirm-cancel', onclick: () => finish(null) }, 'Cancel'),
        h('button', { type: 'button', class: 'bt p', 'data-action': 'lc-confirm-start', onclick: start }, 'Start rework')));
    dialog.addEventListener('cancel', () => finish(null), { once: true });
    dialog.addEventListener('close', () => finish(null), { once: true });
    dialog.onkeydown = ev => {
      if (ev.key !== 'Tab') return;
      const items = [...dialog.querySelectorAll('button')].filter(b => !b.disabled);
      if (!items.length) return;
      if (ev.shiftKey && document.activeElement === items[0]) { ev.preventDefault(); items[items.length - 1].focus(); }
      else if (!ev.shiftKey && document.activeElement === items[items.length - 1]) { ev.preventDefault(); items[0].focus(); }
    };
    dialog.showModal();
    const cancel = dialog.querySelector('[data-action="lc-confirm-cancel"]');
    if (cancel) cancel.focus();
  });
}
