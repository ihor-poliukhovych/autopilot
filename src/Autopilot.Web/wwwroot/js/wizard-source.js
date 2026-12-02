// Step 1 of the add-project wizard takes a folder or a git URL (task 645). A URL is cloned first into an empty folder
// under a parent folder the person picks, then the clone is analyzed like any folder. The server checks everything
// again (only https and ssh, no password in the URL, a target that is empty), so this file only helps the typing.
import { get, post } from './api.js';
import { h, clear, field } from './dom.js';

/** True when the text is meant as a git URL (a scheme, or the scp form user@host:path) and not as a folder. */
export function isGitUrl(text) {
  const t = String(text ?? '').trim();
  return /^[A-Za-z][A-Za-z0-9+.-]*:(\/\/|:)/.test(t) || /^[\w.-]+@[\w.-]+:(?!\/\/)\S+$/.test(t);
}

/** The folder name a clone gets: the last part of the path without ".git". Empty when there is none. */
export function cloneName(url) {
  const t = String(url ?? '').trim().replace(/[/\\]+$/, '');
  const cut = Math.max(t.lastIndexOf('/'), t.lastIndexOf(':'));
  const name = (cut >= 0 ? t.slice(cut + 1) : t).replace(/\.git$/i, '');
  return name === '.' || name === '..' ? '' : name;
}

/** The folder a clone would go into, written with the separator the parent folder uses. */
export function cloneTarget(url, parent) {
  const p = String(parent ?? '').trim().replace(/[/\\]+$/, '');
  const name = cloneName(url);
  if (!p || !name) return '';
  return `${p}${p.includes('\\') ? '\\' : '/'}${name}`;
}

export function formatSize(bytes) {
  if (!bytes || bytes < 1024) return `${bytes || 0} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(0)} KB`;
  return `${(bytes / 1024 / 1024).toFixed(1)} MB`;
}

/** The text of a running clone: the folder, the seconds and the size of what has arrived. */
export function progressText(view) {
  return `Cloning into ${view.target}… ${view.seconds} s, ${formatSize(view.bytes)} so far.`;
}

/**
 * Clones a URL and waits for the end. `onProgress` gets the view of the running clone each time it is read.
 * Resolves with the target folder; rejects with an Error (message: git's own message, `output`: all of git's output).
 */
export async function cloneRepository({ url, parent, onProgress = () => {}, wait = ms => new Promise(r => setTimeout(r, ms)), interval = 1000, start = post, read = get }) {
  let view = await start('/wizard/clone', { url, parent });
  onProgress(view);
  while (view.state === 'running') {
    await wait(interval);
    view = await read(`/wizard/clone/${encodeURIComponent(view.id)}`);
    onProgress(view);
  }
  if (view.state !== 'done') {
    const error = new Error(view.problem || 'git clone failed.');
    error.output = view.output || '';
    throw error;
  }
  return view.target;
}

/**
 * The extra fields for a URL in step 1: the parent folder and the line that says where the clone goes.
 * `box` is hidden while the text is a folder. `refresh()` is called when the text changes; `parent()` is the typed parent folder.
 */
export function urlFields(input, { defaults = () => get('/wizard/clone-defaults') } = {}) {
  const parentInput = h('input', { type: 'text', class: 'mono', placeholder: 'C:\\code', autocomplete: 'off', spellcheck: 'false', 'aria-label': 'Clone into (parent folder)', 'data-part': 'clone-parent' });
  const target = h('p', { class: 'hint', 'data-part': 'clone-target', 'aria-live': 'polite' });
  const box = h('div', { class: 'stack', 'data-part': 'clone-fields', hidden: true },
    field('Clone into (parent folder)', parentInput, 'The clone goes into a new folder inside it. The folder must not exist or must be empty.'), target);
  let asked = false;
  const refresh = () => {
    const url = isGitUrl(input.value);
    box.hidden = !url;
    if (url && !asked && !parentInput.value.trim()) {
      asked = true;
      Promise.resolve(defaults()).then(d => { if (d?.parent && !parentInput.value.trim()) { parentInput.value = d.parent; refresh(); } }, () => {});
    }
    const where = cloneTarget(input.value, parentInput.value);
    clear(target);
    target.append(where ? h('span', {}, 'Will be cloned into ', h('code', {}, where), '.') : 'Type the parent folder to see where the clone goes.');
  };
  parentInput.addEventListener('input', refresh);
  return { box, refresh, parent: () => parentInput.value.trim(), parentInput };
}
