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
      : file.tooBig ? `Too big to show: ${file.added + file.removed} changed ${file.added + file.removed === 1 ? 'line' : 'lines'}. The limit is 2,000 changed lines or 1 MB. Open the branch to read it.`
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
 * `more.load(path, first, last)` and adds them with their old and new numbers; the rest keeps a row. Rows that are there stay
 * as they are, because one of them can hold an editor. What was loaded is kept in `more.cache`, so a new drawing (a comment
 * saved) shows the same lines; `more.live` has the rows of the current drawing, which may be newer than the clicked one. An
 * editor that moves into the loaded rows is shown (`more.reveal`): its file can be folded since the click.
 */
function gapView(file, gap, row, more) {
  const id = `${file.path}\u0000${gap.first}`;
  const rows = h('div', {});
  const control = h('div', {});
  let drawn = 0;
  const button = (next, left) => {
    const el = h('button', { type: 'button', class: 'lc-more', 'data-action': 'lc-more', 'data-key': id },
      `Show ${left} unchanged ${left === 1 ? 'line' : 'lines'}`);
    el.addEventListener('click', async () => {
      el.disabled = true;
      try {
        const got = await more.load(file.path, next, Math.min(gap.last, next + 499));
        if (got.kind !== 'text') { control.replaceChildren(h('p', { class: 'lc-note' }, CONTEXT_WHY[got.kind] || 'These lines cannot be shown')); return; }
        if (!got.lines.length) { el.disabled = false; return; }
        const have = more.cache.get(id) || [];
        if (have.length === next - gap.first) more.cache.set(id, [...have, ...got.lines]); // not twice when a new drawing asked too
        const editor = more.live.get(id)?.();
        more.loaded();
        if (editor) more.reveal(editor);
      } catch (err) {
        const moved = more.moved(err);
        if (moved) { control.replaceChildren(moved); return; }
        el.disabled = false;
        el.textContent = `${err.message || 'The lines could not be read.'} Try again`;
      }
    });
    return el;
  };
  const grow = () => {
    const have = more.cache.get(id) || [];
    let editor = null; // the one that came with a new row; an editor that was here already may be folded away on purpose
    for (; drawn < have.length; drawn++) {
      const number = gap.first + drawn;
      const line = row(file.path, { kind: 'ctx', oldNumber: number + gap.offset, newNumber: number, text: have[drawn] });
      rows.append(line);
      editor ??= line.querySelector('.lc-editor');
    }
    const next = gap.first + drawn;
    control.replaceChildren(...(next <= gap.last ? [button(next, gap.last - next + 1)] : []));
    return editor;
  };
  more.live.set(id, grow);
  grow();
  return h('div', { class: 'lc-gap', 'data-part': 'lc-gap' }, rows, control);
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
 * `commentsOf(path)` gives the comments of a file, for the counts on the heads. `onLoad` runs after lines were loaded, and
 * `moved(err)` gives what to show when the branch has moved (null for another error).
 */
export function changeView(row, placed, { more = null, loadFile = null, commentsOf = () => [], onLoad = () => {}, moved = () => null } = {}) {
  const folds = new Map(); // key -> open
  const boxes = new Map(); // key -> { box, head, body, caret }, filled by each drawing
  const markers = []; // one function per "N comments" mark of the current drawing
  let filesOpen = false; // the fold of the list of files on a phone
  let drawing = 0; // tells a load that a newer drawing has replaced its place
  const loaded = () => { markers.forEach(set => set()); onLoad(); };
  const gapSource = more && { ...more, cache: new Map(), live: new Map(), loaded, moved, reveal: node => draw.reveal(node) };

  const commentMark = count => {
    const el = h('span', { class: 'lc-has', 'data-part': 'lc-has' });
    markers.push(() => { const n = count(); el.hidden = !n; el.textContent = n ? `${n} ${n === 1 ? 'comment' : 'comments'}` : ''; });
    return el;
  };
  // The comments a file holds, said on its head, so a folded box does not hide them: those under a drawn line, those on
  // unchanged lines that are not loaded yet, and all of them while the lines of the file are not here.
  const commentsIn = (f, key) => {
    const file = big.loaded.get(key) || f;
    if (file.folded || file.isBinary) return commentsOf(f.path).length;
    const gaps = more ? gapsOf(file) : [];
    return commentsOf(f.path).filter(c => placed.has(c.id) || (c.side === 'new' && gaps.some(g => c.line >= g.first && c.line <= g.last))).length;
  };
  const fileTitle = (f, marks) => [h('span', { class: 'lc-path' }, marks.isRenamed ? `${f.oldPath} → ${f.path}` : f.path),
    ...CHIPS.map(([mark, name]) => (marks[mark] ? h('span', { class: `lc-mark-chip ${name}` }, name) : null))];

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
    const body = h('div', { class: 'lc-file-body', hidden: !open }, ...fileBody(f, row, gapSource));
    const caret = h('span', { class: 'lc-caret', 'aria-hidden': 'true' }, open ? '▾' : '▸');
    const head = h('button', { type: 'button', class: 'lc-file-head lc-fold', 'data-action': 'lc-fold', 'data-key': key, 'aria-expanded': String(open),
      onclick: () => setOpen(key, !folds.get(key)) },
    caret, ...fileTitle(f, marks), commentMark(() => commentsIn(f, key)), counts(f));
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
  // A file or folder that is not shown is hidden and not taken out of the page: it can hold an editor with unsaved text.
  const PREVIEW = 9;
  const groupOf = path => folderOf(path).split('/').slice(0, 2).join('/');
  const big = { query: '', openGroups: new Set(), allGroups: new Set(), openFiles: new Set(), loaded: new Map(), loading: new Map(), reveal: () => {}, movedIn: null, had: null, view: null };
  const total = list => ({ added: list.reduce((n, f) => n + f.added, 0), removed: list.reduce((n, f) => n + f.removed, 0) });
  // One field for all drawings, so what is typed and the place of the cursor stay.
  const find = h('input', { type: 'text', class: 'lc-find', 'data-part': 'lc-find', 'data-action': 'lc-find', placeholder: 'Find a file by name', 'aria-label': 'Find a file by name', autocomplete: 'off' });
  find.addEventListener('input', () => { big.query = find.value; big.update(); });

  const readFile = async (f, key) => {
    if (!big.loading.has(key)) big.loading.set(key, loadFile(f, key).finally(() => big.loading.delete(key)));
    big.loaded.set(key, await big.loading.get(key));
  };

  const bigFile = (f, key) => {
    const marks = marksOf(f);
    const mine = drawing;
    const slot = h('div', { class: 'lc-file-body lc-big-body', hidden: true });
    let filled = false; // filled once: filling again would throw away an open editor
    const fill = async () => {
      if (filled) return;
      filled = true;
      const queryAtOpen = big.query; // a person who typed after opening the file keeps that text
      const read = f.folded && !f.isBinary && !f.tooBig && !big.loaded.has(key);
      if (read) {
        slot.replaceChildren(h('p', { class: 'muted', 'data-part': 'lc-loading' }, 'Loading the lines…'));
        try {
          await readFile(f, key);
        } catch (err) {
          filled = false;
          big.openFiles.delete(key);
          slot.replaceChildren(moved(err) || h('p', { class: 'lc-error', role: 'alert' }, `${err.message || 'The file could not be read.'} Close it and open it again to try again.`));
          return;
        }
        if (mine !== drawing) return; // a newer drawing shows this file
      }
      slot.replaceChildren(...fileBody(big.loaded.get(key) || f, row, gapSource).filter(Boolean));
      if (read) loaded();
      // An editor of a comment that was in the list of lines not shown moved in here: what hides it must open. While the view
      // is being built (nothing was read) its folders do not exist yet, so bigView does it at the end.
      const editor = slot.querySelector('.lc-editor');
      if (editor && read) big.reveal(editor, big.query !== queryAtOpen);
      else if (editor && slot.hidden && editor !== big.had) big.movedIn = editor; // an editor that was in the view before stays folded
    };
    const caret = h('span', { class: 'lc-caret', 'aria-hidden': 'true' }, '▸');
    const set = open => {
      if (open) big.openFiles.add(key); else big.openFiles.delete(key);
      slot.hidden = !open;
      link.setAttribute('aria-expanded', String(open));
      caret.textContent = open ? '▾' : '▸';
      if (open) fill();
    };
    const link = h('button', { type: 'button', class: 'lc-big-link', 'data-action': 'lc-big-file', 'data-key': key, 'data-file': f.path, 'aria-expanded': 'false',
      onclick: () => set(slot.hidden) },
    caret, ...fileTitle(f, marks), commentMark(() => commentsIn(f, key)), counts(f));
    const item = h('div', { class: 'lc-big-file', 'data-file': f.path }, link, slot);
    if (big.openFiles.has(key)) set(true);
    else if (big.loaded.has(key)) fill(); // closed, but its comments have their lines
    return { item, set };
  };

  const bigGroup = (dir, list, keys) => {
    const items = new Map(list.map(f => [f, bigFile(f, keys.get(f))]));
    const mark = commentMark(() => list.reduce((n, f) => n + commentsIn(f, keys.get(f)), 0));
    const head = h('button', { type: 'button', class: 'lc-big-folder', 'data-action': 'lc-big-folder', 'data-dir': dir,
      onclick: () => { if (big.openGroups.has(dir)) big.openGroups.delete(dir); else big.openGroups.add(dir); update(); } });
    const rest = list.length > PREVIEW ? h('button', { type: 'button', class: 'lc-big-more', 'data-action': 'lc-big-more', 'data-dir': dir,
      onclick: () => { big.allGroups.add(dir); update(); } }) : null;
    const box = h('div', { class: 'lc-big-files' }, ...[...items.values()].map(i => i.item), rest);
    const group = h('div', { class: 'lc-big-group', 'data-dir': dir }, head, box);
    /** Shows what the folds and the field ask for; says whether any file has that name. */
    const update = () => {
      const q = big.query.trim().toLowerCase();
      const hits = q ? list.filter(f => f.path.toLowerCase().includes(q)) : list;
      const shown = new Set(q || big.allGroups.has(dir) ? hits : hits.slice(0, PREVIEW));
      const open = !!q || big.openGroups.has(dir);
      for (const [f, { item }] of items) item.hidden = !shown.has(f);
      group.hidden = !hits.length;
      box.hidden = !open;
      head.setAttribute('aria-expanded', String(open));
      head.replaceChildren(h('span', { class: 'lc-caret', 'aria-hidden': 'true' }, open ? '▾' : '▸'),
        h('span', { class: 'lc-big-dir' }, dir === '' ? 'files in the root' : dir),
        h('span', { class: 'lc-big-count' }, `${hits.length} ${hits.length === 1 ? 'file' : 'files'}`), mark, counts(total(hits)));
      const left = hits.length - shown.size;
      if (rest) { rest.hidden = !left; rest.textContent = `${left} more ${left === 1 ? 'file' : 'files'}`; }
      return hits.length > 0;
    };
    const reveal = (node, keepQuery = false) => {
      const at = [...items.values()].find(i => i.item.contains(node));
      if (!at) return;
      if (at.item.hidden && !keepQuery) { big.query = find.value = ''; big.allGroups.add(dir); }
      big.openGroups.add(dir);
      at.set(true);
      big.update();
    };
    return { group, update, reveal };
  };

  const bigView = (files, keys) => {
    const byDir = new Map();
    for (const f of files) {
      const dir = groupOf(f.path);
      if (!byDir.has(dir)) byDir.set(dir, []);
      byDir.get(dir).push(f);
    }
    const groups = [...byDir].sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0)).map(([dir, list]) => bigGroup(dir, list, keys));
    const none = h('p', { class: 'empty', 'data-part': 'lc-big-none' }, 'No file has that name.');
    big.update = () => { none.hidden = groups.filter(g => g.update()).length > 0; };
    big.reveal = (node, keepQuery) => groups.forEach(g => g.reveal(node, keepQuery));
    big.update();
    if (big.movedIn) big.reveal(big.movedIn);
    big.movedIn = null;
    big.had = null;
    return h('div', { class: 'lc-big', 'data-part': 'lc-big' },
      h('div', { class: 'banner info', 'data-part': 'lc-big-note' }, 'This change is very big, so all files are folded. Open the ones you need: each file loads when you open it.'),
      find, h('div', { class: 'lc-big-list', 'data-part': 'lc-big-list' }, ...groups.map(g => g.group), none));
  };

  const draw = (files, { large = false } = {}) => {
    const keys = keysOf(files);
    drawing++;
    boxes.clear();
    markers.length = 0;
    gapSource?.live.clear();
    big.had = big.view?.querySelector('.lc-editor') || null; // the editor of the view that this drawing replaces
    const view = large ? bigView(files, keys)
      : h('div', { class: 'lc-layout' }, fileList(files, keys), h('div', { class: 'lc-boxes', 'data-part': 'lc-boxes' }, ...files.map(f => fileBox(f, keys.get(f)))));
    big.view = large ? view : null;
    markers.forEach(set => set());
    return view;
  };
  /** Opens whatever hides this element: a folded box, a folder, or a file the field does not find. */
  draw.reveal = node => {
    for (const [key, { box }] of boxes) if (box.contains(node)) setOpen(key, true);
    big.reveal(node);
  };
  return draw;
}

/**
 * The comments that no drawn line holds, as a list (`element`, null when there is none). `refresh` takes out those that got
 * their line since, when a file or unchanged lines were loaded. The others stay untouched: one can be open in an editor.
 */
export function lostList(comments, card, placed) {
  const rows = comments.filter(c => !placed.has(c.id)).map(c => ({ id: c.id, el: h('div', {}, card(c)) }));
  const element = rows.length ? h('div', { class: 'lc-lost', role: 'group', 'aria-label': 'Comments on lines not shown', 'data-part': 'lc-lost' },
    h('h4', { class: 'sec' }, 'Comments on lines not shown'), ...rows.map(r => r.el)) : null;
  const refresh = () => {
    for (const r of rows) if (placed.has(r.id)) r.el.remove();
    if (element && rows.every(r => placed.has(r.id))) element.remove();
  };
  return { element, refresh };
}
