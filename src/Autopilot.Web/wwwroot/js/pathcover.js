// Which files a list of writable glob patterns covers (the same meaning as the gate: ** crosses folders, * does not).
const regexOf = pattern => {
  const p = pattern.trim().replace(/\\/g, '/').replace(/^\.\//, '');
  let out = '';
  for (let i = 0; i < p.length; i++) {
    const c = p[i];
    if (c === '*' && p[i + 1] === '*') {
      i++;
      if (p[i + 1] === '/') { i++; out += '(?:.*/)?'; } else out += '.*';
    } else if (c === '*') out += '[^/]*';
    else if (c === '?') out += '[^/]';
    else out += c.replace(/[.+^${}()|[\]\\]/g, '\\$&');
  }
  return new RegExp('^' + out + '$', 'i');
};

export function isWritable(path, patterns) {
  const p = path.replace(/\\/g, '/');
  return (patterns || []).filter(Boolean).some(x => regexOf(x).test(p));
}

// Root entries (folders end with "/") that no pattern covers. A folder counts as covered when a pattern matches a file in it.
export function notWritable(rootEntries, patterns) {
  return (rootEntries || []).filter(e => (e.endsWith('/')
    ? !isWritable(e + 'x', patterns) && !isWritable(e + 'x/y', patterns)
    : !isWritable(e, patterns)));
}
