// Pure route decisions for the hash router; app.js draws the pages. Kept free of imports so Node tests can load it.

/** Project tabs shown in the tab bar. */
export const TAB_IDS = ['inbox', 'tasks', 'pipeline', 'pool', 'automations', 'knowledge', 'settings'];

/** Old project addresses that still open their page (they sit under the Inbox tab). Run addresses redirect (D-056). */
export const LEGACY_IDS = ['needs'];

/**
 * Turns a location hash into a route: { name: 'needs' | 'projects' | 'new' | 'project' | 'not-found', ... }.
 * An old Decisions address (#/p/key/decisions[/file]) is a Knowledge route with `redirect`: the address to put in the bar.
 * '#/' and '#/projects' (the Projects page, the home), '#/needs' (the Needs-you list) and '#/new' are the known
 * top-level addresses; anything else is not found.
 */
export function parseRoute(hash) {
  const parts = String(hash ?? '').replace(/^#\/?/, '').split('/').filter(Boolean).map(decodeURIComponent);
  if (parts[0] === 'p' && parts[1] && parts[2] === 'decisions') {
    // The Decisions tab is gone (task 832): its addresses open the Decisions group of the Knowledge page, with the record open.
    const file = parts[3];
    const rest = file ? ['docs/adr/' + file] : ['decisions'];
    return { name: 'project', key: parts[1], tab: 'knowledge', rest, redirect: `#/p/${encodeURIComponent(parts[1])}/knowledge/${encodeURIComponent(rest[0])}` };
  }
  if (parts[0] === 'p' && parts[1]) return { name: 'project', key: parts[1], tab: parts[2] || 'inbox', rest: parts.slice(3) };
  if (parts[0] === 'new') return { name: 'new' };
  if (parts[0] === 'needs' && parts.length === 1) return { name: 'needs' };
  if (parts.length === 0 || parts[0] === 'projects' || (parts[0] === 'p' && parts.length === 1)) return { name: 'projects' };
  return { name: 'not-found', path: '#/' + parts.join('/') };
}

/**
 * The same address with another project key: '#/p/old/tasks/12' becomes '#/p/new/tasks/12'. Used when a project was
 * renamed and the old key is only an alias (ADR 0087). Anything that is not a project address is returned as it is.
 */
export function withProjectKey(hash, key) {
  const text = String(hash ?? '');
  const m = /^#\/?p\/[^/?#]+/.exec(text);
  return m ? '#/p/' + encodeURIComponent(key) + text.slice(m[0].length) : text;
}

/** The page a project tab opens: a known tab, a legacy page, or 'not-found'. */
export function projectPage(tab) {
  if (TAB_IDS.includes(tab)) return tab;
  if (LEGACY_IDS.includes(tab)) return tab;
  return 'not-found';
}
