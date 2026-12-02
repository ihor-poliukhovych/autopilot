// Which files an agent may write: the writable paths as the wizard and the New task form show them (task 595).
// Pure functions, no imports, so they run anywhere (the wizard, the New task form and Node tests).

/** Root files a new project usually has and a first task often names. */
export const ROOT_DOCS = ['README.md', 'CONTRIBUTING.md'];

/** A writable-path pattern as a regular expression: ** crosses folders, * and ? stay inside one, a trailing slash means the whole folder. */
export function globToRegExp(pattern) {
  let p = String(pattern ?? '').trim().replace(/\\/g, '/').replace(/^\.\//, '');
  if (p.endsWith('/')) p += '**';
  let out = '';
  for (let i = 0; i < p.length; i += 1) {
    const c = p[i];
    if (c === '*' && p[i + 1] === '*') {
      i += 1;
      if (p[i + 1] === '/') { i += 1; out += '(?:.*/)?'; } else out += '.*';
    } else if (c === '*') out += '[^/]*';
    else if (c === '?') out += '[^/]';
    else out += c.replace(/[.+^${}()|[\]\\]/g, '\\$&');
  }
  return new RegExp(`^${out}$`, 'i');
}

/** True when the path matches one of the writable patterns. */
export function isWritable(path, patterns) {
  const file = String(path ?? '').trim().replace(/\\/g, '/').replace(/^\.\//, '');
  return (patterns || []).some(p => String(p ?? '').trim() && globToRegExp(p).test(file));
}

/** The root docs that the writable patterns do not cover, in the order of ROOT_DOCS. */
export function notWritableDocs(patterns) {
  return ROOT_DOCS.filter(f => !isWritable(f, patterns));
}

/** The line of the Paths step: "Not writable: README.md, CONTRIBUTING.md, ...". Empty when the patterns cover every root doc. */
export function notWritableText(patterns) {
  const missing = notWritableDocs(patterns);
  return missing.length ? `Not writable: ${missing.join(', ')}, ...` : '';
}

const FILE_NAME = /(?<![\w./:@-])((?:[\w.-]+\/)*[\w.-]*[A-Za-z][\w.-]*\.[A-Za-z][A-Za-z0-9]{0,5})(?![\w/-])/g;
const SKIP = /^(?:e\.g|i\.e|etc|vs|v\d)\.?$/i;

/** File names a task text mentions (README.md, docs/guide.md, src/app/main.ts): the words that look like a path with an extension. */
export function filesNamed(text) {
  const found = [];
  const withoutLinks = String(text ?? '').replace(/\b[a-z][a-z0-9+.-]*:\/\/\S+/gi, ' ');
  for (const m of withoutLinks.matchAll(FILE_NAME)) {
    const name = m[1].replace(/^\.\//, '').replace(/\.+$/, '');
    if (!SKIP.test(name) && !found.includes(name)) found.push(name);
  }
  // The upper-case name of a root doc without its extension ("a short CONTRIBUTING note") names that file too.
  for (const m of withoutLinks.matchAll(/(?<![\w./-])(README|CONTRIBUTING|CHANGELOG)(?![\w./-])/g)) {
    const name = `${m[1]}.md`;
    if (!found.includes(name)) found.push(name);
  }
  return found;
}

/** The files the text names that no writable pattern covers. */
export function namedOutside(text, patterns) {
  return filesNamed(text).filter(f => !isWritable(f, patterns));
}

/** The warning of the New task form for a title and description, or '' when every named file is writable. */
export function outsideWarning(text, patterns) {
  const outside = namedOutside(text, patterns);
  if (!outside.length) return '';
  return `${outside.join(', ')} ${outside.length === 1 ? 'is' : 'are'} not writable in this project. An agent run would be refused.`;
}
