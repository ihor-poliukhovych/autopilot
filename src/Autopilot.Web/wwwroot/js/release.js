// The release selector in the project header, next to the tabs (task 198). One read of the project's releases per route;
// the pages ask `releaseUrl` for their addresses so every list follows the selection. Changing it only re-reads the page:
// it never starts, stops or changes a run.
import { get } from './api.js';
import { h } from './dom.js';
import { chosenRelease, rememberRelease, releaseOptions, withRelease, ALL } from './releasemodel.js';

const state = new Map(); // project key -> { info, selection }

function store() { try { return localStorage; } catch { return null; } }

/** Reads the releases of the project and fixes the selection for this route. Never throws: without releases the selection is "all". */
export async function loadReleases(key) {
  let info = null;
  try { info = await get(`/projects/${encodeURIComponent(key)}/releases`); } catch { info = null; }
  const selection = store() ? chosenRelease(store(), key, info) : (info?.current ?? ALL);
  state.set(key, { info, selection: info?.releases?.length ? selection : ALL });
  return state.get(key);
}

/** The address with the project's release selection added. */
export function releaseUrl(key, url) { return withRelease(url, state.get(key)?.selection); }

/** The selector, or null when the project defines no release. onChange runs after the choice is stored. */
export function releaseSelect(key, onChange) {
  const entry = state.get(key);
  if (!entry?.info?.releases?.length) return null;
  const select = h('select', { id: 'release-select', class: 'release-select', 'data-part': 'release-select', 'aria-label': 'Release' },
    ...releaseOptions(entry.info).map(o => h('option', { value: o.value }, o.count == null ? o.label : `${o.label} (${o.count})`)));
  select.value = entry.selection;
  select.addEventListener('change', () => {
    entry.selection = select.value;
    if (store()) rememberRelease(store(), key, select.value);
    onChange();
  });
  return h('label', { class: 'release-pick', for: 'release-select' }, h('span', {}, 'Release'), select);
}
