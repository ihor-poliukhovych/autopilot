// The release selector in the project header, next to the tabs (task 198). One read of the project's releases per route;
// the pages ask `releaseUrl` for their addresses so every list follows the selection. Changing it only re-reads the page:
// it never starts, stops or changes a run.
import { get } from './api.js';
import { h } from './dom.js';
import { chosenRelease, rememberRelease, releaseOptions, withRelease, ALL, NONE } from './releasemodel.js';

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

/** Sets the selection of the project (state, storage and the header select), as the selector's change does. Returns false for an unknown project. */
export function chooseRelease(key, value) {
  const entry = state.get(key);
  if (!entry) return false;
  entry.selection = value;
  if (store()) rememberRelease(store(), key, value);
  const select = globalThis.document?.getElementById?.('release-select');
  if (select) select.value = value;
  return true;
}

/** The project's releases and the selection in the header, as read for this route. */
export function releaseChoice(key) { return state.get(key) ?? { info: null, selection: ALL }; }

export const releaseName = value => (value === NONE ? 'No release' : value);

/**
 * The release of a run about to start (task 804): the header's selection, or under "All releases" a choice that starts
 * at the current release. Null for a project without releases. The value is read once, when the run starts.
 */
export function runReleaseControl(key, onChange = () => {}) {
  const { info, selection } = releaseChoice(key);
  const releases = info?.releases ?? [];
  if (!releases.length) return null;
  if (selection !== ALL) return { element: h('b', { 'data-part': 'run-release' }, releaseName(selection)), value: () => selection };
  const select = h('select', { 'data-part': 'run-release', 'aria-label': 'Release of this run' },
    ...[...releases.map(r => r.name), NONE].map(v => h('option', { value: v }, releaseName(v))));
  select.value = info.current ?? NONE;
  select.addEventListener('change', onChange);
  return { element: select, value: () => select.value };
}

/** The branch of a named release, or null for "none" and for an unknown name. */
export function releaseBranch(key, name) { return releaseChoice(key).info?.releases?.find(r => r.name === name)?.branch ?? null; }

/** The selector, or null when the project defines no release. onChange runs after the choice is stored. */
export function releaseSelect(key, onChange) {
  const entry = state.get(key);
  if (!entry?.info?.releases?.length) return null;
  const select = h('select', { id: 'release-select', class: 'release-select', 'data-part': 'release-select', 'aria-label': 'Release' },
    ...releaseOptions(entry.info).map(o => h('option', { value: o.value }, o.count == null ? o.label : `${o.label} (${o.count})`)));
  select.value = entry.selection;
  select.addEventListener('change', () => {
    chooseRelease(key, select.value);
    onChange();
  });
  return h('label', { class: 'release-pick', for: 'release-select' }, h('span', {}, 'Release'), select);
}
