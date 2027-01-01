// What the System diff tab knows about the files of a change: their folders, their marks and how they are drawn.
import { h } from './dom.js';

/** The folder of a file path ('' for a file in the root). */
export const folderOf = path => (path.includes('/') ? path.slice(0, path.lastIndexOf('/')) : '');

/** Files of tests: a folder named test(s) or ending in .Tests, or a name like X.test.js, X.spec.ts, XTests.cs, test_x.py. */
export function isTestPath(path) {
  const parts = String(path).replace(/\\/g, '/').split('/');
  const name = parts.pop() || '';
  return parts.some(p => /^tests?$/i.test(p) || /\.tests?$/i.test(p) || /^__tests__$/.test(p))
    || /(\.|_)(test|spec)\.[^.]+$/i.test(name) || /^test_/i.test(name) || /Tests?\.[^.]+$/.test(name);
}

/** The marks a file shows: new and deleted come from git's header lines (the server reads them), renamed from the two paths. */
export function marksOf(file) {
  return {
    isNew: !!file.isNew,
    isDeleted: !!file.isDeleted,
    isRenamed: !!file.oldPath && file.oldPath !== file.path,
    isTest: isTestPath(file.path),
  };
}

/** The files grouped by folder, in the order the folders first appear. */
export function groupByFolder(files) {
  const groups = new Map();
  for (const f of files) {
    const dir = folderOf(f.path);
    if (!groups.has(dir)) groups.set(dir, []);
    groups.get(dir).push(f);
  }
  return [...groups].map(([dir, list]) => ({ dir, files: list }));
}

/** One line on what the hunks of a file cannot show: its mode, or why there is no line at all. Null when there is nothing to add. */
export function noteOf(file) {
  const { isNew, isDeleted, isRenamed } = marksOf(file);
  const mode = file.oldMode && file.newMode ? `Mode ${file.oldMode} → ${file.newMode}` : null;
  const why = file.hunks.length ? null
    : file.isBinary ? 'Binary file, its content is not shown'
      : isNew ? 'New empty file' : isDeleted ? 'Deleted empty file' : isRenamed ? 'Renamed, no content change' : mode ? null : 'No lines to show';
  return [mode, why].filter(Boolean).join(' · ') || null;
}

const counts = f => h('span', { class: 'lc-counts' }, h('span', { class: 'lc-n add' }, `+${f.added}`), ' ', h('span', { class: 'lc-n del' }, `−${f.removed}`));
const CHIPS = [['isNew', 'new'], ['isDeleted', 'deleted'], ['isRenamed', 'renamed'], ['isTest', 'test']];

/**
 * The list of files and one folding box per file; the returned function draws them and keeps the folds over drawings.
 * `row(path, line)` draws a line and adds the ids of the comments under it to `placed`. Everything is kept by the place of
 * a file in the list, not by its path: a step that changed a file in two commits has two entries for it.
 */
export function changeView(row, placed) {
  const folds = new Map(); // index -> open
  let boxes = []; // index -> { box, head, body, caret }, filled by each drawing
  let filesOpen = false; // the fold of the list of files on a phone

  const setOpen = (i, open) => {
    const { head, body, caret } = boxes[i];
    folds.set(i, open);
    body.hidden = !open;
    head.setAttribute('aria-expanded', String(open));
    caret.textContent = open ? '▾' : '▸';
  };

  const fileBox = (f, i) => {
    const marks = marksOf(f);
    if (!folds.has(i)) folds.set(i, !marks.isTest); // files of tests start folded
    const open = folds.get(i);
    const before = placed.size;
    const note = noteOf(f);
    const body = h('div', { class: 'lc-file-body', hidden: !open },
      note ? h('p', { class: 'lc-note', 'data-part': 'lc-file-note' }, note) : null,
      ...f.hunks.map(hunk => h('div', { class: 'lc-hunk' },
        h('div', { class: 'lc-hunk-head' }, hunk.header),
        ...hunk.lines.map(line => row(f.path, line)))));
    const comments = placed.size - before; // said on the head, so a folded box does not hide them
    const caret = h('span', { class: 'lc-caret', 'aria-hidden': 'true' }, open ? '▾' : '▸');
    const head = h('button', { type: 'button', class: 'lc-file-head lc-fold', 'data-action': 'lc-fold', 'data-key': String(i), 'aria-expanded': String(open),
      onclick: () => setOpen(i, !folds.get(i)) },
    caret, h('span', { class: 'lc-path' }, marks.isRenamed ? `${f.oldPath} → ${f.path}` : f.path),
    ...CHIPS.map(([mark, name]) => (marks[mark] ? h('span', { class: `lc-mark-chip ${name}` }, name) : null)),
    comments ? h('span', { class: 'lc-has', 'data-part': 'lc-has' }, `${comments} ${comments === 1 ? 'comment' : 'comments'}`) : null,
    counts(f));
    const box = h('div', { class: 'lc-file lc-box', 'data-file': f.path, 'data-test': String(marks.isTest) }, head, body);
    boxes.push({ box, head, body, caret });
    return box;
  };

  const fileList = files => {
    const at = new Map(files.map((f, i) => [f, i]));
    const toggle = h('button', { type: 'button', class: 'bt lc-files-toggle', 'data-action': 'lc-files-toggle', 'aria-expanded': String(filesOpen) }, `Files (${files.length})`);
    const setList = open => { filesOpen = open; toggle.setAttribute('aria-expanded', String(open)); nav.classList.toggle('open', open); };
    const goTo = i => {
      const { box, head } = boxes[i];
      setOpen(i, true);
      setList(false); // before the scroll: on a phone the closed list moves the boxes up
      if (typeof box.scrollIntoView === 'function') box.scrollIntoView({ block: 'start' });
      head.focus();
    };
    const nav = h('nav', { class: `lc-files${filesOpen ? ' open' : ''}`, 'data-part': 'lc-files', 'aria-label': 'Files' }, toggle,
      h('div', { class: 'lc-files-list' }, ...groupByFolder(files).map(g => h('div', { class: 'lc-group', 'data-dir': g.dir },
        h('div', { class: 'lc-dir' }, g.dir === '' ? '/' : `${g.dir}/`),
        ...g.files.map(f => h('button', { type: 'button', class: 'lc-file-link', 'data-action': 'lc-goto', 'data-key': String(at.get(f)), 'data-file': f.path, onclick: () => goTo(at.get(f)) },
          h('span', { class: 'lc-name' }, f.path.slice(g.dir === '' ? 0 : g.dir.length + 1)),
          counts(f)))))));
    toggle.addEventListener('click', () => setList(!filesOpen));
    return nav;
  };

  return files => {
    boxes = [];
    return h('div', { class: 'lc-layout' }, fileList(files), h('div', { class: 'lc-boxes', 'data-part': 'lc-boxes' }, ...files.map(fileBox)));
  };
}
