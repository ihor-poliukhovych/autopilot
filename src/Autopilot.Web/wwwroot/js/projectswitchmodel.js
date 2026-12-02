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

// Most recently used first. recent maps key -> time of last use; projects never used keep their order, after the used ones.
export function orderRecent(projects, recent) {
  const used = (p) => Number(recent?.[p.key]) || 0;
  return (projects ?? []).map((p, i) => ({ p, i })).sort((a, b) => used(b.p) - used(a.p) || a.i - b.i).map((x) => x.p);
}

// 'azure' for Azure DevOps, else 'local' (local tasks).
export function sourceOf(p) {
  return p?.taskSource === 'azure-devops' ? 'azure' : 'local';
}

// counts maps key -> { inbox, running }. A project not read yet has null counts: the row shows a loading state, never 0.
export function countsOf(counts, key) {
  const c = counts?.[key];
  if (!c) return { inbox: null, running: null, loading: true };
  return { inbox: Number(c.inbox) || 0, running: Number(c.running) || 0, loading: false };
}

// The browser tab title: "<Page> · <Project>", never "Autopilot · Autopilot". Pages that belong to no project use the app name.
export function pageTitle(page, project) {
  const name = String(project ?? '').trim() || 'Autopilot';
  return `${page} · ${name}`;
}

export function switcherItems(projects, currentKey, recent, counts) {
  return orderRecent(projects, recent).map((p) => ({
    ...countsOf(counts, p.key),
    source: sourceOf(p),
    key: p.key,
    name: projectName(p),
    initial: initial(p),
    hue: hue(p.key),
    current: p.key === currentKey,
  }));
}

// The search field shows only above this many projects.
export const SEARCH_ABOVE = 5;

export function showSearch(count) {
  return count > SEARCH_ABOVE;
}

// Filters the rows by name, case-insensitive; an empty query keeps all.
export function filterItems(items, query) {
  const q = String(query ?? '').trim().toLowerCase();
  return q ? (items ?? []).filter((i) => i.name.toLowerCase().includes(q)) : (items ?? []);
}

// The button text: the current project, else the first line of what to do. Never a "Choose" option.
export function buttonLabel(projects, currentKey) {
  const cur = (projects ?? []).find((p) => p.key === currentKey);
  if (cur) return projectName(cur);
  return projects?.length ? 'Projects' : 'No projects yet';
}
