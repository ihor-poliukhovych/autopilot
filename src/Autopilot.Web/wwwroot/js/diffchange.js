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
      : file.tooBig ? `Too big to show: ${file.added + file.removed} changed lines. Open the branch to read it.`
      : isNew ? 'New empty file' : isDeleted ? 'Deleted empty file' : isRenamed ? 'Renamed, no content change' : mode ? null : 'No lines to show';
  return [mode, why].filter(Boolean).join(' · ') || null;
}

export const counts = f => h('span', { class: 'lc-counts' }, h('span', { class: 'lc-n add' }, `+${f.added}`), ' ', h('span', { class: 'lc-n del' }, `−${f.removed}`));
export const CHIPS = [['isNew', 'new'], ['isDeleted', 'deleted'], ['isRenamed', 'renamed'], ['isTest', 'test']];

const HUNK = /^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@/;

/** The lines a hunk covers, from its header: where each side starts (a side with no line starts after the line it names) and where the new side ends. */
export function hunkRange(hunk) {
  const m = HUNK.exec(hunk.header);
  if (!m) return null;
  const oc = m[2] === undefined ? 1 : Number(m[2]);
  const nc = m[4] === undefined ? 1 : Number(m[4]);
  const oldStart = Number(m[1]) + (oc === 0 ? 1 : 0);
  const newStart = Number(m[3]) + (nc === 0 ? 1 : 0);
  return { oldStart, newStart, oldEnd: oldStart + oc - 1, newEnd: newStart + nc - 1 };
}

/**
 * The runs of unchanged lines of a file: before the first hunk, between two hunks and (when the file's length is known)
 * after the last. Each is { first, last, offset }: new line numbers, and old number = new number + offset.
 */
export function gapsOf(file) {
  if (file.isNew || file.isDeleted || file.isBinary || !file.hunks.length) return [];
  const ranges = file.hunks.map(hunkRange);
  if (ranges.some(r => !r)) return [];
  const gaps = [{ after: -1, first: 1, last: ranges[0].newStart - 1, offset: ranges[0].oldStart - ranges[0].newStart }];
  for (let i = 1; i < ranges.length; i++) {
    gaps.push({ after: i - 1, first: ranges[i - 1].newEnd + 1, last: ranges[i].newStart - 1, offset: ranges[i].oldStart - ranges[i].newStart });
  }
  const end = ranges[ranges.length - 1];
  if (Number.isInteger(file.newLineCount)) gaps.push({ after: ranges.length - 1, first: end.newEnd + 1, last: file.newLineCount, offset: end.oldEnd - end.newEnd });
  return gaps.filter(g => g.last >= g.first);
}

const CONTEXT_WHY = { binary: 'Binary file, its content is not shown', toobig: 'Too big to show these lines', missing: 'These lines are not in the branch' };

/**
 * One row "Show N unchanged lines" and the lines it has loaded so far. A click loads the next (at most 500) lines through
 * `more.load(path, first, last)` and draws them with their old and new numbers; the rest keeps a row. What was loaded is
 * kept in `more.cache`, so a new drawing (a comment saved) shows the same lines.
 */
function gapView(file, gap, row, more) {
  const id = `${file.path}\u0000${gap.first}`;
  const holder = h('div', { class: 'lc-gap', 'data-part': 'lc-gap' });
  const draw = () => {
    const have = more.cache.get(id) || [];
    const next = gap.first + have.length;
    const left = gap.last - next + 1;
    const rows = have.map((text, i) => row(file.path, { kind: 'ctx', oldNumber: gap.first + i + gap.offset, newNumber: gap.first + i, text }));
    let control = null;
    if (left > 0) {
      const button = h('button', { type: 'button', class: 'lc-more', 'data-action': 'lc-more', 'data-key': id },
        `Show ${left} unchanged ${left === 1 ? 'line' : 'lines'}`);
      button.addEventListener('click', async () => {
        button.disabled = true;
        try {
          const got = await more.load(file.path, next, Math.min(gap.last, next + 499));
          if (got.kind !== 'text') { holder.replaceChildren(h('p', { class: 'lc-note' }, CONTEXT_WHY[got.kind] || 'These lines cannot be shown')); return; }
          if (!got.lines.length) { button.disabled = false; return; }
          more.cache.set(id, [...have, ...got.lines]);
          draw();
        } catch (err) {
          button.disabled = false;
          button.textContent = `${err.message || 'The lines could not be read.'} Try again`;
        }
      });
      control = button;
    }
    holder.replaceChildren(...rows, ...(control ? [control] : []));
  };
  draw();
  return holder;
}

/** The inside of a file's box: its note, and its hunks with the unchanged lines between them (when `more` can load them). */
export function fileBody(f, row, more = null) {
  const note = noteOf(f);
  const gaps = more ? gapsOf(f) : [];
  const gapAt = i => { const g = gaps.find(e => e.after === i); return g ? gapView(f, g, row, more) : null; };
  return [
    note ? h('p', { class: 'lc-note', 'data-part': 'lc-file-note' }, note) : null,
    gapAt(-1),
    ...f.hunks.flatMap((hunk, i) => [
      h('div', { class: 'lc-hunk' },
        h('div', { class: 'lc-hunk-head' }, hunk.header),
        ...hunk.lines.map(line => row(f.path, line))),
      gapAt(i),
    ]),
  ];
}

/**
 * The list of files and one folding box per file; the returned function draws them and keeps the folds over drawings.
 * `row(path, line)` draws a line and adds the ids of the comments under it to `placed`. Everything is kept by path and
 * occurrence: a step that changed a file in two commits has two entries for it, and another list of files has other places.
 */
export function changeView(row, placed, { more = null, loadFile = null } = {}) {
  const folds = new Map(); // key -> open
  const boxes = new Map(); // key -> { box, head, body, caret }, filled by each drawing
  let filesOpen = false; // the fold of the list of files on a phone

  const keysOf = files => {
    const seen = new Map();
    return new Map(files.map(f => {
      const n = seen.get(f.path) || 0;
      seen.set(f.path, n + 1);
      return [f, `${f.path}#${n}`];
    }));
  };

  const setOpen = (key, open) => {
    const { head, body, caret } = boxes.get(key);
    folds.set(key, open);
    body.hidden = !open;
    head.setAttribute('aria-expanded', String(open));
    caret.textContent = open ? '▾' : '▸';
  };

  const fileBox = (f, key) => {
    const marks = marksOf(f);
    if (!folds.has(key)) folds.set(key, !marks.isTest); // files of tests start folded
    const open = folds.get(key);
    const before = placed.size;
    const body = h('div', { class: 'lc-file-body', hidden: !open }, ...fileBody(f, row, more));
    const comments = placed.size - before; // said on the head, so a folded box does not hide them
    const caret = h('span', { class: 'lc-caret', 'aria-hidden': 'true' }, open ? '▾' : '▸');
    const head = h('button', { type: 'button', class: 'lc-file-head lc-fold', 'data-action': 'lc-fold', 'data-key': key, 'aria-expanded': String(open),
      onclick: () => setOpen(key, !folds.get(key)) },
    caret, h('span', { class: 'lc-path' }, marks.isRenamed ? `${f.oldPath} → ${f.path}` : f.path),
    ...CHIPS.map(([mark, name]) => (marks[mark] ? h('span', { class: `lc-mark-chip ${name}` }, name) : null)),
    comments ? h('span', { class: 'lc-has', 'data-part': 'lc-has' }, `${comments} ${comments === 1 ? 'comment' : 'comments'}`) : null,
    counts(f));
    const box = h('div', { class: 'lc-file lc-box', 'data-file': f.path, 'data-test': String(marks.isTest) }, head, body);
    boxes.set(key, { box, head, body, caret });
    return box;
  };

  const fileList = (files, keys) => {
    const toggle = h('button', { type: 'button', class: 'bt lc-files-toggle', 'data-action': 'lc-files-toggle', 'aria-expanded': String(filesOpen) }, `Files (${files.length})`);
    const setList = open => { filesOpen = open; toggle.setAttribute('aria-expanded', String(open)); nav.classList.toggle('open', open); };
    const goTo = key => {
      const { box, head } = boxes.get(key);
      setOpen(key, true);
      setList(false); // before the scroll: on a phone the closed list moves the boxes up
      if (typeof box.scrollIntoView === 'function') box.scrollIntoView({ block: 'start' });
      head.focus();
    };
    const nav = h('nav', { class: `lc-files${filesOpen ? ' open' : ''}`, 'data-part': 'lc-files', 'aria-label': 'Files' }, toggle,
      h('div', { class: 'lc-files-list' }, ...groupByFolder(files).map(g => h('div', { class: 'lc-group', 'data-dir': g.dir },
        h('div', { class: 'lc-dir' }, g.dir === '' ? '/' : `${g.dir}/`),
        ...g.files.map(f => h('button', { type: 'button', class: 'lc-file-link', 'data-action': 'lc-goto', 'data-key': keys.get(f), 'data-file': f.path, onclick: () => goTo(keys.get(f)) },
          h('span', { class: 'lc-name' }, f.path.slice(g.dir === '' ? 0 : g.dir.length + 1)),
          counts(f)))))));
    toggle.addEventListener('click', () => setList(!filesOpen));
    return nav;
  };

  // A very big change: the files folded into folders, a field that finds a file by name, and each file read when it is opened.
  const PREVIEW = 9;
  const groupOf = path => folderOf(path).split('/').slice(0, 2).join('/');
  const bigState = { query: '', openGroups: new Set(), allGroups: new Set(), openFiles: new Set(), loaded: new Map() };
  const total = list => ({ added: list.reduce((n, f) => n + f.added, 0), removed: list.reduce((n, f) => n + f.removed, 0) });

  const bigFile = (f, key, keys) => {
    const marks = marksOf(f);
    const slot = h('div', { class: 'lc-file-body lc-big-body', hidden: true });
    const fill = async () => {
      const got = bigState.loaded.get(key);
      if (f.folded && !got && !f.isBinary && !f.tooBig) {
        slot.replaceChildren(h('p', { class: 'muted', 'data-part': 'lc-loading' }, 'Loading the lines…'));
        try {
          bigState.loaded.set(key, await loadFile(f, key));
        } catch (err) {
          slot.replaceChildren(h('p', { class: 'lc-error', role: 'alert' }, `${err.message || 'The file could not be read.'} Close it and open it again to try again.`));
          bigState.openFiles.delete(key);
          return;
        }
      }
      slot.replaceChildren(...fileBody(bigState.loaded.get(key) || f, row, more));
    };
    const caretSpan = h('span', { class: 'lc-caret', 'aria-hidden': 'true' }, '▸');
    const set = open => {
      if (open) bigState.openFiles.add(key); else bigState.openFiles.delete(key);
      slot.hidden = !open;
      link.setAttribute('aria-expanded', String(open));
      caretSpan.textContent = open ? '▾' : '▸';
      if (open) fill();
    };
    const link = h('button', { type: 'button', class: 'lc-big-link', 'data-action': 'lc-big-file', 'data-key': key, 'data-file': f.path, 'aria-expanded': 'false',
      onclick: () => set(slot.hidden) },
    caretSpan, h('span', { class: 'lc-path' }, f.path),
    ...CHIPS.map(([mark, name]) => (marks[mark] ? h('span', { class: `lc-mark-chip ${name}` }, name) : null)),
    counts(f));
    const item = h('div', { class: 'lc-big-file', 'data-file': f.path }, link, slot);
    if (bigState.openFiles.has(key)) set(true);
    return item;
  };

  const bigView = (files, keys) => {
    const list = h('div', { class: 'lc-big-list', 'data-part': 'lc-big-list' });
    const find = h('input', { type: 'text', class: 'lc-find', 'data-part': 'lc-find', placeholder: 'Find a file by name', 'aria-label': 'Find a file by name', autocomplete: 'off' });
    find.value = bigState.query;
    const items = new Map(files.map(f => [f, bigFile(f, keys.get(f), keys)]));
    const fill = () => {
      const q = bigState.query.trim().toLowerCase();
      const shown = q ? files.filter(f => f.path.toLowerCase().includes(q)) : files;
      const groups = new Map();
      for (const f of shown) {
        const g = groupOf(f.path);
        if (!groups.has(g)) groups.set(g, []);
        groups.get(g).push(f);
      }
      list.replaceChildren(...[...groups].sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0)).map(([g, inGroup]) => {
        const open = !!q || bigState.openGroups.has(g);
        const many = !q && !bigState.allGroups.has(g) && inGroup.length > PREVIEW;
        const sum = total(inGroup);
        const head = h('button', { type: 'button', class: 'lc-big-folder', 'data-action': 'lc-big-folder', 'data-dir': g, 'aria-expanded': String(open),
          onclick: () => { if (bigState.openGroups.has(g)) bigState.openGroups.delete(g); else bigState.openGroups.add(g); fill(); } },
        h('span', { class: 'lc-caret', 'aria-hidden': 'true' }, open ? '▾' : '▸'),
        h('span', { class: 'lc-big-dir' }, g === '' ? 'files in the root' : g),
        h('span', { class: 'lc-big-count' }, `${inGroup.length} ${inGroup.length === 1 ? 'file' : 'files'}`),
        counts(sum));
        const rest = many ? inGroup.length - PREVIEW : 0;
        return h('div', { class: 'lc-big-group', 'data-dir': g }, head,
          open ? h('div', { class: 'lc-big-files' },
            ...(many ? inGroup.slice(0, PREVIEW) : inGroup).map(f => items.get(f)),
            rest ? h('button', { type: 'button', class: 'lc-big-more', 'data-action': 'lc-big-more', 'data-dir': g,
              onclick: () => { bigState.allGroups.add(g); fill(); } }, `${rest} more ${rest === 1 ? 'file' : 'files'}`) : null) : null);
      }));
      if (!shown.length) list.replaceChildren(h('p', { class: 'empty', 'data-part': 'lc-big-none' }, 'No file has that name.'));
    };
    find.addEventListener('input', () => { bigState.query = find.value; fill(); });
    fill();
    return h('div', { class: 'lc-big', 'data-part': 'lc-big' },
      h('div', { class: 'banner info', 'data-part': 'lc-big-note' }, 'This change is very big, so all files are folded. Open the ones you need: each file loads when you open it.'),
      find, list);
  };

  return (files, { large = false } = {}) => {
    const keys = keysOf(files);
    boxes.clear();
    if (large) return bigView(files, keys);
    return h('div', { class: 'lc-layout' }, fileList(files, keys), h('div', { class: 'lc-boxes', 'data-part': 'lc-boxes' }, ...files.map(f => fileBox(f, keys.get(f)))));
  };
}
