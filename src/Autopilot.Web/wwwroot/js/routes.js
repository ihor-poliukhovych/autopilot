// Pure route decisions for the hash router; app.js draws the pages. Kept free of imports so Node tests can load it.

/** Project tabs shown in the tab bar. */
export const TAB_IDS = ['inbox', 'tasks', 'pipeline', 'pool', 'knowledge', 'settings'];

/** Old project addresses that still open their page (they sit under the Inbox tab). */
export const LEGACY_IDS = ['runs', 'run', 'needs'];

/**
 * Turns a location hash into a route: { name: 'projects' | 'new' | 'project' | 'not-found', ... }.
 * '#/', '#/projects' and '#/new' are the known top-level addresses; anything else is not found.
 */
export function parseRoute(hash) {
  const parts = String(hash ?? '').replace(/^#\/?/, '').split('/').filter(Boolean).map(decodeURIComponent);
  if (parts[0] === 'p' && parts[1]) return { name: 'project', key: parts[1], tab: parts[2] || 'inbox', rest: parts.slice(3) };
  if (parts[0] === 'new') return { name: 'new' };
  if (parts.length === 0 || parts[0] === 'projects' || (parts[0] === 'p' && parts.length === 1)) return { name: 'projects' };
  return { name: 'not-found', path: '#/' + parts.join('/') };
}

/** The page a project tab opens: a known tab, a legacy page ('run' opens 'runs'), or 'not-found'. */
export function projectPage(tab) {
  if (TAB_IDS.includes(tab)) return tab;
  if (tab === 'run') return 'runs';
  if (LEGACY_IDS.includes(tab)) return tab;
  return 'not-found';
}
