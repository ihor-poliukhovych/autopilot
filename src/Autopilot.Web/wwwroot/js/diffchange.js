// What the System diff tab knows about the files of a change: their folders and their marks.

/** The folder of a file path ('' for a file in the root). */
export const folderOf = path => (path.includes('/') ? path.slice(0, path.lastIndexOf('/')) : '');

/** Files of tests: a folder named test(s) or ending in .Tests, or a name like X.test.js, X.spec.ts, XTests.cs, test_x.py. */
export function isTestPath(path) {
  const parts = String(path).replace(/\\/g, '/').split('/');
  const name = parts.pop() || '';
  return parts.some(p => /^tests?$/i.test(p) || /\.tests?$/i.test(p) || /^__tests__$/.test(p))
    || /(\.|_)(test|spec)\.[^.]+$/i.test(name) || /^test_/i.test(name) || /Tests?\.[^.]+$/.test(name);
}

/** The marks a file shows: new and deleted come from the hunk header (-0,0 or +0,0), renamed from the two paths. */
export function marksOf(file) {
  const first = file.hunks && file.hunks[0] ? file.hunks[0].header : '';
  return {
    isNew: /^@@ -0,0 /.test(first),
    isDeleted: / \+0,0 @@/.test(first),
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
