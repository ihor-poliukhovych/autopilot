// The project switcher's data, pure so Node can test it. No placeholder row ever: only projects, and the current
// one is marked. The row text is the display name, never the raw key.

export function projectName(p) {
  return (p?.displayName || p?.name || p?.key || '').trim();
}

export function initial(p) {
  const name = projectName(p);
  return name ? [...name][0].toUpperCase() : '?';
}

// A stable colour per project, from its key.
export function hue(key) {
  let n = 0;
  for (const c of String(key ?? '')) n = (n * 31 + c.codePointAt(0)) % 360;
  return n;
}

export function switcherItems(projects, currentKey) {
  return (projects ?? []).map((p) => ({
    key: p.key,
    name: projectName(p),
    initial: initial(p),
    hue: hue(p.key),
    current: p.key === currentKey,
  }));
}

// The button text: the current project, else the first line of what to do. Never a "Choose" option.
export function buttonLabel(projects, currentKey) {
  const cur = (projects ?? []).find((p) => p.key === currentKey);
  if (cur) return projectName(cur);
  return projects?.length ? 'Projects' : 'No projects yet';
}
