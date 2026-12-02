import { isWritable } from './pathcover.js';

// Bare file names (no folder) are taken as root files only for these kinds; "Program.cs" alone could live under src/.
const ROOT_KINDS = /\.(md|txt|rst|ya?ml|toml|json|slnx?)$/i;
const NAME = /(?<![\w@/.:-])(?:\.\/)?[\w.-]+(?:\/[\w.-]+)*\.[A-Za-z][A-Za-z0-9]{0,7}(?![\w/-])/g;

/** The file names a task text names: paths with a folder, and bare root-file names like README.md. */
export function namedFiles(text) {
  const out = [];
  for (const m of String(text || '').matchAll(NAME)) {
    const name = m[0].replace(/^\.\//, '');
    if (/^\d+(\.\d+)*$/.test(name) || /^(e\.g|i\.e)\.?$/i.test(name)) continue;
    if (!name.includes('/') && !ROOT_KINDS.test(name)) continue;
    if (!out.includes(name)) out.push(name);
  }
  return out;
}

/** The files the text names that no writable pattern covers. Empty when there are no patterns to compare with. */
export function nonWritableNamed(text, patterns) {
  const list = (patterns || []).filter(p => typeof p === 'string' && p.trim());
  if (!list.length) return [];
  return namedFiles(text).filter(f => !isWritable(f, list));
}

/** The warning text, or '' when nothing is named outside the writable paths. */
export function nonWritableWarning(text, patterns) {
  const names = nonWritableNamed(text, patterns);
  return names.length ? `Not writable: ${names.join(', ')}. The writable paths do not cover ${names.length === 1 ? 'this file' : 'these files'}, so an agent run that changes ${names.length === 1 ? 'it' : 'them'} is refused.` : '';
}

/** A warning line (role=status) that follows `source` (an input or textarea) and the writable patterns `getPatterns()`. */
export function warningLine(h, source, getPatterns, extra = () => '') {
  const el = h('p', { class: 'muted small te-nonwritable', 'data-part': 'nonwritable-warning', role: 'status' });
  const draw = () => {
    const text = nonWritableWarning(`${source.value || ''}\n${extra()}`, getPatterns());
    el.textContent = text;
    el.hidden = !text;
  };
  source.addEventListener('input', draw);
  el.refresh = draw;
  draw();
  return el;
}
