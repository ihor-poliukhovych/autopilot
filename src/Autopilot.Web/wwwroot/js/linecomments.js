import { get, post } from './api.js';
import { h, put, clear, badge } from './dom.js';

const base = key => `/projects/${encodeURIComponent(key)}`;

/** The key a comment is filed under on the page: side and number of the line in one file. */
export const lineKey = (file, side, line) => `${file}\u0000${side}\u0000${line}`;

/** The side and number a comment on this diff line uses: removed lines are the old side, the others the new side. */
export function anchorOf(line) {
  return line.kind === 'del' ? { side: 'old', line: line.oldNumber } : { side: 'new', line: line.newNumber };
}

/**
 * The 'Changed lines' section under the explainer frame (task 213). The app draws it itself: the frame is sandboxed.
 * It reads the run's diff lines and the task's comments once; an open editor is never rebuilt, because the element is kept.
 */
export function changedLines(key, run) {
  const root = h('section', { class: 'lc', 'data-part': 'changed-lines', 'aria-label': 'Changed lines' });
  let comments = [];
  let editing = null; // { key } of the line being commented on
  const show = (...children) => put(clear(root), ...children);

  const reload = async () => {
    show(h('p', { class: 'muted', 'data-part': 'lc-loading' }, 'Loading the changed lines…'));
    try {
      const [diff, list] = await Promise.all([
        get(`${base(key)}/runs/${encodeURIComponent(run.id)}/diff-lines`),
        get(`${base(key)}/tasks/${encodeURIComponent(run.workItemId)}/line-comments`),
      ]);
      comments = list;
      draw(diff);
    } catch (err) {
      show(
        h('div', { class: 'banner bad', role: 'alert' }, err.message || 'The changed lines could not be read.',
          ' ', h('button', { type: 'button', class: 'link', 'data-action': 'lc-retry', onclick: reload }, 'Try again')));
    }
  };

  const save = async (file, side, line, text, diff) => {
    const saved = await post(`${base(key)}/runs/${encodeURIComponent(run.id)}/line-comments`, { file, side, line, text });
    comments = [...comments, saved];
    editing = null;
    draw(diff);
  };

  const editor = (file, anchor, diff) => {
    const area = h('textarea', { class: 'lc-text', rows: 3, placeholder: 'What should change on this line?', 'aria-label': `Comment on line ${anchor.line} of ${file}` });
    const saveBtn = h('button', { type: 'button', class: 'primary sm', 'data-action': 'lc-save', disabled: true }, 'Save comment');
    const errorLine = h('p', { class: 'lc-error', role: 'alert', hidden: true });
    const sync = () => { saveBtn.disabled = area.value.trim().length === 0; };
    const doSave = async () => {
      if (saveBtn.disabled) return;
      saveBtn.disabled = true;
      try { await save(file, anchor.side, anchor.line, area.value, diff); }
      catch (err) { errorLine.textContent = err.message || 'The comment was not saved.'; errorLine.hidden = false; sync(); }
    };
    area.addEventListener('input', sync);
    area.addEventListener('keydown', ev => {
      if (ev.key === 'Escape') { editing = null; draw(diff); }
      else if (ev.key === 'Enter' && (ev.ctrlKey || ev.metaKey)) { ev.preventDefault(); doSave(); }
    });
    saveBtn.addEventListener('click', doSave);
    setTimeout(() => area.focus(), 0);
    return h('div', { class: 'lc-editor', 'data-part': 'lc-editor' }, area, errorLine,
      h('div', { class: 'lc-actions' },
        h('button', { type: 'button', class: 'sm', 'data-action': 'lc-cancel', onclick: () => { editing = null; draw(diff); } }, 'Cancel'),
        saveBtn));
  };

  const card = c => h('div', { class: 'lc-card', 'data-part': 'lc-comment', 'data-id': c.id },
    h('div', { class: 'lc-head' }, h('b', {}, 'You'), ' ', h('span', { class: 'lc-where' }, `${c.file}:${c.line}`)),
    h('p', { class: 'lc-body' }, c.text));

  const row = (file, line, diff) => {
    const anchor = anchorOf(line);
    const here = comments.filter(c => c.file === file && c.side === anchor.side && c.line === anchor.line);
    const open = editing && editing.key === lineKey(file, anchor.side, anchor.line);
    const mark = line.kind === 'add' ? '+' : line.kind === 'del' ? '−' : ' ';
    const plus = h('button', { type: 'button', class: 'lc-plus', 'data-action': 'lc-add', 'aria-label': `Comment on line ${anchor.line} of ${file}`,
      onclick: () => { editing = { key: lineKey(file, anchor.side, anchor.line) }; draw(diff); } }, '+');
    return h('div', { class: `lc-row ${line.kind}${open ? ' lc-on' : ''}` },
      h('div', { class: 'lc-line' },
        h('span', { class: 'lc-add' }, plus),
        h('span', { class: 'lc-no' }, line.oldNumber === null ? '' : String(line.oldNumber)),
        h('span', { class: 'lc-no' }, line.newNumber === null ? '' : String(line.newNumber)),
        h('span', { class: 'lc-mark' }, mark),
        h('code', { class: 'lc-code' }, line.text)),
      ...here.map(card),
      open ? editor(file, anchor, diff) : null);
  };

  const draw = diff => {
    const files = diff.files || [];
    show(
      h('h4', { class: 'sec' }, 'Changed lines ', h('span', { class: 'c' }, `${files.length} files · +${diff.added} −${diff.removed}`)),
      h('p', { class: 'lc-note' }, badge('Local only', ''), ' Comments stay here and are not mirrored to the pull request yet.'),
      comments.length === 0 ? h('p', { class: 'empty', 'data-part': 'lc-empty' }, 'No comments yet. Hover a line and press +, or Tab to it.') : null,
      ...files.map(f => h('div', { class: 'lc-file', 'data-file': f.path },
        h('div', { class: 'lc-file-head' }, f.path === f.oldPath ? f.path : `${f.oldPath} → ${f.path}`, ' ',
          h('span', { class: 'c' }, `+${f.added} −${f.removed}`)),
        ...f.hunks.map(hunk => h('div', { class: 'lc-hunk' },
          h('div', { class: 'lc-hunk-head' }, hunk.header),
          ...hunk.lines.map(line => row(f.path, line, diff)))))));
  };

  reload();
  return root;
}
