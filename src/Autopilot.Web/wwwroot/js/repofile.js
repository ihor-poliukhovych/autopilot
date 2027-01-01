// A file of the project's repository that a task's description links to (ADR 0342): a relative link to an .html, .png,
// .jpg, .gif or .webp file shows the drawing, the path under it, "Enlarge" (a window over the page) and "Open the file".
// HTML is only ever shown in a sandboxed frame without scripts; the server serves it under a policy that blocks every
// request and only for a path the saved description links to.
import { h } from './dom.js';

const EXTENSION = /\.(html|png|jpg|gif|webp)$/i;

/** True for a relative path this preview may show: no leading slash, no backslash, colon, empty, dot or .git segment. */
export function isRepoFilePath(path) {
  const text = String(path ?? '');
  if (!text || text.length > 400 || /[\\:\u0000-\u001f]/.test(text) || !EXTENSION.test(text)) return false;
  return text.split('/').every(s => s !== '' && s !== '.' && s !== '..' && s.toLowerCase() !== '.git');
}

export const repoFileUrl = (key, id, path) =>
  `/api/projects/${encodeURIComponent(key)}/tasks/${encodeURIComponent(id)}/repo-file?path=${encodeURIComponent(path)}`;

const isHtml = path => /\.html$/i.test(path);

// The drawing: an HTML file in a frame that may not run scripts, a picture as an image.
const drawing = (path, url, cls) => isHtml(path)
  ? h('iframe', { class: cls, src: url, sandbox: true, loading: 'lazy', referrerpolicy: 'no-referrer', title: path })
  : h('img', { class: cls, src: url, alt: path, loading: 'lazy' });

/** Whether the server has the file: false only for an answer of 404; a failed request leaves the preview in place. */
async function defaultCheck(url) {
  try {
    const answer = await fetch(url, { credentials: 'same-origin' });
    answer.body?.cancel?.();
    return answer.status !== 404;
  } catch { return true; }
}

let open = null;

/** The window over the page: the path, "Open the file" and a close button over the drawing. Escape or a click outside closes it. */
export function openFileWindow(path, url, opener) {
  if (open) open.close(false);
  const closeButton = h('button', { type: 'button', class: 'rf-close', 'aria-label': 'Close the window', onclick: () => close() }, '×');
  const original = h('a', { class: 'btn sm rf-original', href: url, target: '_blank', rel: 'noopener noreferrer' }, 'Open the file ↗');
  const stage = h('div', { class: 'rf-stage' }, drawing(path, url, isHtml(path) ? 'rf-frame' : 'rf-img'));
  const box = h('div', { class: 'rf-window', role: 'dialog', 'aria-modal': 'true', 'aria-label': path, 'data-part': 'repo-file-window' },
    h('div', { class: 'rf-top' }, h('code', { class: 'rf-path' }, path), h('span', { class: 'rf-tools' }, original, closeButton)), stage);
  const overlay = h('div', { class: 'rf-overlay', onclick: ev => { if (ev.target === overlay || ev.target === stage) close(); } }, box);
  const onKey = ev => {
    if (ev.key === 'Escape') { ev.preventDefault(); close(); }
    else if (ev.key === 'Tab') { // keep the focus inside the window
      const items = [original, closeButton];
      const here = items.indexOf(document.activeElement);
      const to = ev.shiftKey ? (here <= 0 ? items.length - 1 : here - 1) : (here === items.length - 1 ? 0 : here + 1);
      ev.preventDefault();
      items[to].focus();
    }
  };
  function close(restore = true) {
    document.removeEventListener('keydown', onKey, true);
    overlay.remove();
    open = null;
    if (restore && opener && typeof opener.focus === 'function') opener.focus();
  }
  document.addEventListener('keydown', onKey, true);
  document.body.append(overlay);
  closeButton.focus();
  open = { close, overlay };
  return open;
}

/**
 * The preview of a linked repository file, or null for a path this preview does not show. `check(url)` says whether the
 * server has the file (a promise of false shows the path and "This file is not in the repository.").
 */
export function repoFilePreview(key, taskId, path, { check = defaultCheck } = {}) {
  if (!taskId || !isRepoFilePath(path)) return null;
  const url = repoFileUrl(key, taskId, path);
  const stage = h('div', { class: 'desc-file-stage' });
  const caption = h('figcaption', {}, h('code', { class: 'desc-file-path' }, path));
  const figure = h('figure', { class: 'desc-mockup desc-file', 'data-part': 'repo-file-preview' }, stage, caption);
  const enlarge = h('button', { type: 'button', class: 'sm', 'data-action': 'enlarge-file', onclick: () => openFileWindow(path, url, enlarge) }, 'Enlarge');
  const original = h('a', { class: 'btn sm', href: url, target: '_blank', rel: 'noopener noreferrer' }, 'Open the file ↗');
  Promise.resolve(check(url)).then(found => {
    if (found === false) {
      stage.append(h('p', { class: 'desc-file-missing muted', 'data-part': 'repo-file-missing' }, 'This file is not in the repository.'));
      return;
    }
    stage.append(drawing(path, url, isHtml(path) ? 'desc-mockup-frame' : 'desc-file-img'));
    caption.append(enlarge, original);
  });
  return figure;
}
