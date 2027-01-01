import { get, post, put as putRequest, del } from './api.js';
import { h, put, clear, badge, toast } from './dom.js';
import { notifyPending } from './nextbar.js';
import { marksOf, groupByFolder } from './diffchange.js';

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
 * under a line (the parts other than the whole branch cannot name a line of the branch).
 */
export function changedLines(key, run, options = {}) {
  const layout = options.layout === 'change' ? 'change' : 'section';
  const canComment = options.canComment !== false;
  const root = h('section', { class: layout === 'change' ? 'lc lc-change' : 'lc', 'data-part': 'changed-lines', 'aria-label': layout === 'change' ? 'Change' : 'Changed lines' });
  const taskId = run.workItemId;
  const folds = new Map(); // path -> open, kept over drawings
  const boxes = new Map(); // path -> { box, head, body }, filled by each drawing
  let filesOpen = false; // the fold of the list of files on a phone
  let diff = null;
  let state = { comments: [], mirror: { enabled: false, pullRequestId: null }, active: null, busy: false };
  let editing = null; // { key } of the line being commented on
  let editingComment = null; // id of the saved comment being edited
  let focusAfter = null; // the key of the '+' button that takes the focus after the next drawing
  let stale = false; // a read arrived while an editor was open
  const announce = h('p', { class: 'sr-only', role: 'status', 'data-part': 'lc-status' });
  const show = (...children) => put(clear(root), ...children, announce);
  const say = text => { announce.textContent = text; };
  const stateUrl = () => `${base(key)}/tasks/${encodeURIComponent(taskId)}/rework-state?runId=${encodeURIComponent(run.id)}`;

  const readState = async () => { state = await get(stateUrl()); };

  const reload = async () => {
    show(h('p', { class: 'muted', 'data-part': 'lc-loading' }, 'Loading the changed lines…'));
    try {
      const [d] = await Promise.all([options.data ? Promise.resolve(options.data) : get(`${base(key)}/runs/${encodeURIComponent(run.id)}/diff-lines`), readState()]);
      diff = d;
      draw();
    } catch (err) {
      show(
        h('div', { class: 'banner bad', role: 'alert' }, err.message || 'The changed lines could not be read.',
          ' ', h('button', { type: 'button', class: 'bt g', 'data-action': 'lc-retry', onclick: reload }, 'Try again')));
    }
  };

  const busyEditing = () => editing !== null || editingComment !== null;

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
    editingComment = null;
    if (stale) { stale = false; readState().then(draw).catch(() => draw()); } else draw();
  };

  const upsert = saved => { state = { ...state, comments: state.comments.map(c => c.id === saved.id ? saved : c) }; };

  const saveNew = async (file, side, line, text) => {
    const saved = await post(`${base(key)}/runs/${encodeURIComponent(run.id)}/line-comments`, { file, side, line, text });
    state = { ...state, comments: [...state.comments, saved] };
    focusAfter = lineKey(file, side, line);
    say(saved.mirrorStatus === 'failed' ? 'Comment saved. It was not sent to the pull request.' : 'Comment saved.');
    closeEditors();
  };

  const saveEdit = async (comment, text) => {
    upsert(await putRequest(`${base(key)}/line-comments/${encodeURIComponent(comment.id)}`, { text }));
    focusAfter = lineKey(comment.file, comment.side, comment.line);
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

  const sendAgain = async comment => {
    try {
      const saved = await post(`${base(key)}/line-comments/${encodeURIComponent(comment.id)}/mirror`);
      upsert(saved);
      say(saved.mirrorStatus === 'sent' ? `Sent to PR !${saved.pullRequestId}.` : 'Still not sent to the pull request.');
    } catch (err) { toast(err.message || 'The comment was not sent.', true); }
    if (busyEditing()) stale = true; else draw();
  };

  const remove = async comment => {
    try {
      await del(`${base(key)}/line-comments/${encodeURIComponent(comment.id)}`);
      state = { ...state, comments: state.comments.filter(c => c.id !== comment.id) };
      say('Comment deleted.');
    } catch (err) { toast(err.message || 'The comment was not deleted.', true); }
    draw();
  };

  const card = comment => {
    const status = statusOf(comment);
    if (editingComment === comment.id) {
      return editor({ label: `Edit the comment on ${whereOf(comment)}`, initial: comment.text, onSave: text => saveEdit(comment, text), onCancel: closeEditors });
    }
    const badgeEl = status === 'ok' ? badge(`On PR !${comment.pullRequestId}`, 'ok')
      : status === 'bad' ? badge('Not sent to PR', 'bad')
      : status === 'run' ? badge(`In rework #${comment.reworkJobId}`, 'run') : null;
    return h('div', { class: `lc-card${status === 'bad' ? ' lc-bad' : ''}`, 'data-part': 'lc-comment', 'data-id': comment.id, 'data-status': status },
      h('div', { class: 'lc-head' }, h('b', {}, 'You'), ' ', h('span', { class: 'lc-where' }, whereOf(comment)), ' ', badgeEl),
      h('p', { class: 'lc-body' }, comment.text),
      status === 'bad' && comment.mirrorError ? h('p', { class: 'lc-error', 'data-part': 'lc-reason' }, comment.mirrorError) : null,
      status === 'run' ? null : h('div', { class: 'lc-actions' },
        status === 'bad' ? h('button', { type: 'button', class: 'bt g', 'data-action': 'lc-resend', onclick: () => sendAgain(comment) }, 'Send again') : null,
        h('button', { type: 'button', class: 'bt i pico', 'data-action': 'lc-edit', title: 'Edit the comment', 'aria-label': 'Edit the comment', onclick: () => { editingComment = comment.id; draw(); } }, '✎'),
        h('button', { type: 'button', class: 'bt g', 'data-action': 'lc-delete', onclick: () => remove(comment) }, 'Delete')));
  };

  const row = (file, line) => {
    const anchor = anchorOf(line);
    const id = lineKey(file, anchor.side, anchor.line);
    const here = canComment ? state.comments.filter(c => c.file === file && c.side === anchor.side && c.line === anchor.line) : [];
    const open = canComment && editing && editing.key === id;
    const mark = line.kind === 'add' ? '+' : line.kind === 'del' ? '−' : ' ';
    const plus = canComment ? h('button', { type: 'button', class: 'lc-plus', 'data-action': 'lc-add', 'data-key': id, 'aria-label': `Comment on line ${anchor.line} of ${file}`,
      onclick: () => { editing = { key: id }; draw(); } }, '+') : null;
    return h('div', { class: `lc-row ${line.kind}${open ? ' lc-on' : ''}` },
      h('div', { class: 'lc-line' },
        h('span', { class: 'lc-add' }, plus),
        h('span', { class: 'lc-no' }, line.oldNumber === null ? '' : String(line.oldNumber)),
        h('span', { class: 'lc-no' }, line.newNumber === null ? '' : String(line.newNumber)),
        h('span', { class: 'lc-mark' }, mark),
        h('code', { class: 'lc-code' }, line.text)),
      ...here.map(card),
      open ? editor({
        label: `Comment on line ${anchor.line} of ${file}`,
        onSave: text => saveNew(file, anchor.side, anchor.line, text),
        onCancel: () => { focusAfter = id; closeEditors(); },
      }) : null);
  };

  // The count and the mirror state. "Start rework" is on the next-step bar of the panel, on every tab.
  const bar = () => {
    const pending = pendingOf(state.comments).length;
    return h('div', { class: 'lc-bar', 'data-part': 'lc-bar' },
      h('span', { class: 'lc-count' }, h('b', {}, String(pending)), pending === 1 ? ' comment ready for rework' : ' comments ready for rework'),
      state.mirror.enabled ? badge(`Mirrored to PR !${state.mirror.pullRequestId}`, 'ok') : badge('Local only', ''),
      state.active ? badge(`Rework run #${state.active.jobId} · ${state.active.step}`, 'run') : null);
  };

  // The new drawing: the top bar, the list of files on the left and one folding box per file on the right.
  const startRework = async trigger => {
    const job = await reworkDialog({ key, taskId, list: pendingOf(state.comments), trigger });
    if (job) { await readState().catch(() => { /* the next 10 s read shows the run */ }); draw(); }
  };

  const goTo = path => {
    const target = boxes.get(path);
    if (!target) return;
    setOpen(path, true);
    filesOpen = false;
    if (typeof target.box.scrollIntoView === 'function') target.box.scrollIntoView({ block: 'start' });
    target.head.focus();
  };

  const setOpen = (path, open) => {
    folds.set(path, open);
    const target = boxes.get(path);
    if (!target) return;
    target.body.hidden = !open;
    target.head.setAttribute('aria-expanded', String(open));
    target.caret.textContent = open ? '▾' : '▸';
  };

  const chips = marks => [
    marks.isNew ? h('span', { class: 'lc-mark-chip new' }, 'new') : null,
    marks.isDeleted ? h('span', { class: 'lc-mark-chip deleted' }, 'deleted') : null,
    marks.isRenamed ? h('span', { class: 'lc-mark-chip renamed' }, 'renamed') : null,
    marks.isTest ? h('span', { class: 'lc-mark-chip test' }, 'test') : null,
  ];

  const fileBox = f => {
    const marks = marksOf(f);
    const open = folds.has(f.path) ? folds.get(f.path) : !marks.isTest; // files of tests start folded
    const caret = h('span', { class: 'lc-caret', 'aria-hidden': 'true' }, open ? '▾' : '▸');
    const head = h('button', { type: 'button', class: 'lc-file-head lc-fold', 'data-action': 'lc-fold', 'aria-expanded': String(open),
      onclick: () => setOpen(f.path, !folds.get(f.path)) },
    caret, h('span', { class: 'lc-path' }, marks.isRenamed ? `${f.oldPath} → ${f.path}` : f.path), ...chips(marks),
    h('span', { class: 'lc-counts' }, h('span', { class: 'lc-n add' }, `+${f.added}`), ' ', h('span', { class: 'lc-n del' }, `−${f.removed}`)));
    const body = h('div', { class: 'lc-file-body', hidden: !open },
      ...(f.hunks.length ? f.hunks : []).map(hunk => h('div', { class: 'lc-hunk' },
        h('div', { class: 'lc-hunk-head' }, hunk.header),
        ...hunk.lines.map(line => row(f.path, line)))));
    folds.set(f.path, open);
    const box = h('div', { class: 'lc-file lc-box', 'data-file': f.path, 'data-test': String(marks.isTest) }, head, body);
    boxes.set(f.path, { box, head, body, caret });
    return box;
  };

  const fileList = files => {
    const toggle = h('button', { type: 'button', class: 'bt lc-files-toggle', 'data-action': 'lc-files-toggle', 'aria-expanded': String(filesOpen) }, `Files (${files.length})`);
    const nav = h('nav', { class: `lc-files${filesOpen ? ' open' : ''}`, 'data-part': 'lc-files', 'aria-label': 'Files' }, toggle,
      h('div', { class: 'lc-files-list' }, ...groupByFolder(files).map(g => h('div', { class: 'lc-group', 'data-dir': g.dir },
        h('div', { class: 'lc-dir' }, g.dir === '' ? '/' : `${g.dir}/`),
        ...g.files.map(f => h('button', { type: 'button', class: 'lc-file-link', 'data-action': 'lc-goto', 'data-file': f.path, onclick: () => goTo(f.path) },
          h('span', { class: 'lc-name' }, f.path.slice(g.dir === '' ? 0 : g.dir.length + 1)),
          h('span', { class: 'lc-counts' }, h('span', { class: 'lc-n add' }, `+${f.added}`), ' ', h('span', { class: 'lc-n del' }, `−${f.removed}`))))))));
    toggle.addEventListener('click', () => { filesOpen = !filesOpen; toggle.setAttribute('aria-expanded', String(filesOpen)); nav.classList.toggle('open', filesOpen); });
    return nav;
  };

  const changeBar = () => {
    const pending = pendingOf(state.comments).length;
    const rework = h('button', { type: 'button', class: 'bt p', 'data-action': 'lc-rework', disabled: !canStartRework(state.comments, state.busy) }, 'Start rework');
    rework.addEventListener('click', () => startRework(rework));
    return h('div', { class: 'lc-bar', 'data-part': 'lc-bar' },
      h('span', { class: 'lc-count' }, h('b', {}, String(pending)), pending === 1 ? ' comment not sent yet' : ' comments not sent yet'),
      state.mirror.enabled ? badge(`Mirrored to PR !${state.mirror.pullRequestId}`, 'ok') : null,
      state.active ? badge(`Rework run #${state.active.jobId} · ${state.active.step}`, 'run') : null,
      rework);
  };

  const drawChange = () => {
    const files = diff.files || [];
    boxes.clear();
    show(
      changeBar(),
      canComment ? null : h('div', { class: 'banner info', 'data-part': 'lc-scope-note' }, 'Comments can be added in Whole branch only: the other parts cannot name the line.'),
      h('div', { class: 'lc-layout' }, fileList(files), h('div', { class: 'lc-boxes', 'data-part': 'lc-boxes' }, ...files.map(fileBox))));
    if (focusAfter) {
      const target = [...root.querySelectorAll('[data-action="lc-add"]')].find(b => b.getAttribute('data-key') === focusAfter);
      focusAfter = null;
      if (target) target.focus();
    }
  };

  const draw = () => {
    notifyPending(taskId, state.busy ? [] : pendingOf(state.comments));
    if (layout === 'change') { drawChange(); return; }
    const files = diff.files || [];
    show(
      h('h4', { class: 'sec' }, 'Changed lines ', h('span', { class: 'c' }, `${files.length} files · +${diff.added} −${diff.removed}`)),
      bar(),
      state.mirror.enabled ? null
        : h('div', { class: 'banner info', 'data-part': 'lc-local-note' }, 'Comments stay here and are not mirrored to the pull request.'),
      state.comments.length === 0 ? h('p', { class: 'empty', 'data-part': 'lc-empty' }, 'No comments yet. Hover a line and press +, or Tab to it.') : null,
      ...files.map(f => h('div', { class: 'lc-file', 'data-file': f.path },
        h('div', { class: 'lc-file-head' }, f.path === f.oldPath ? f.path : `${f.oldPath} → ${f.path}`, ' ',
          h('span', { class: 'c' }, `+${f.added} −${f.removed}`)),
        ...f.hunks.map(hunk => h('div', { class: 'lc-hunk' },
          h('div', { class: 'lc-hunk-head' }, hunk.header),
          ...hunk.lines.map(line => row(f.path, line)))))));
    if (focusAfter) {
      const target = [...root.querySelectorAll('[data-action="lc-add"]')].find(b => b.getAttribute('data-key') === focusAfter);
      focusAfter = null;
      if (target) target.focus();
    }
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
