// Images in task descriptions: the reference format, how a description shows them, and how a text area takes them
// (paste, drag and drop, file picker). The server checks the type and the size again.
import { upload } from './api.js';
import { h, clear, toast } from './dom.js';
import { renderMarkdownNodes } from './markdown.js';
import { openImageViewer } from './imageviewer.js';
import { repoFilePreview } from './repofile.js';

export const IMAGE_TYPES = ['image/png', 'image/jpeg', 'image/gif', 'image/webp'];
export const MAX_IMAGE_BYTES = 5 * 1024 * 1024;

// Only a name the server's store can have made: no slash, no dot segment, a known extension.
const NAME = '[0-9a-f]{32}\\.(?:png|jpg|gif|webp)';
const REFERENCE = new RegExp(`^attachment:(${NAME})$`);
const IN_TEXT = () => new RegExp(`!\\[([^\\]\\n]*)\\]\\(attachment:(${NAME})\\)`, 'g');

/** The stored name of "attachment:<name>", or null for any other address. */
export const attachmentName = reference => REFERENCE.exec(String(reference ?? ''))?.[1] ?? null;

/**
 * The page's address of an image that lives in the tracker (the attachment endpoint of a work item), or null for any other
 * address. The server fetches it with the tracker's own sign-in, so the browser never asks the tracker and holds no token.
 */
export const trackerImageUrl = (key, reference) => {
  try {
    const url = new URL(String(reference ?? ''));
    if (url.protocol !== 'https:' || !/\/_apis\/wit\/attachments\//i.test(url.pathname)) return null;
    return `/api/projects/${encodeURIComponent(key)}/tracker-image?url=${encodeURIComponent(url.href)}`;
  } catch { return null; }
};

export const attachmentUrl = (key, name) => `/api/projects/${encodeURIComponent(key)}/attachments/${name}`;

/** The images a text shows: [{ alt, name }], in order. */
export const imagesIn = text => [...String(text ?? '').matchAll(IN_TEXT())].map(m => ({ alt: m[1], name: m[2] }));

/** A stored image as a link to its full size. */
export function imageLink(key, { alt, name }) {
  const url = attachmentUrl(key, name);
  return h('a', { class: 'desc-image', href: url, target: '_blank', rel: 'noopener noreferrer', title: 'Open the image in a new tab' },
    h('img', { src: url, alt: alt || 'image', loading: 'lazy' }));
}

/**
 * A stored image as a square tile (cropped to fill, the name on a shade). A click or Enter opens the viewer in the
 * page for `images` (the list the description fills in as it renders); the link keeps the address for a new tab.
 */
export function imageTile(key, { alt, name, url: given }, images = []) {
  const url = given ?? attachmentUrl(key, name);
  const entry = { alt: alt || 'image', name, url };
  images.push(entry);
  const tile = h('a', { class: 'desc-image desc-tile', href: url, target: '_blank', rel: 'noopener noreferrer', title: 'View the image', 'data-part': 'image-tile' },
    h('img', { src: url, alt: entry.alt, loading: 'lazy' }),
    h('span', { class: 'desc-tile-name' }, entry.alt));
  tile.addEventListener('click', ev => {
    if (ev.ctrlKey || ev.metaKey || ev.shiftKey || ev.button > 0) return; // modified clicks keep the browser's new tab
    ev.preventDefault();
    openImageViewer(images, images.indexOf(entry), tile);
  });
  return tile;
}

// Only the path the Spec step writes a task's mockup to.
const MOCKUP = /^docs\/design\/task-(\d{1,9})-mockup\.html$/;

export const mockupUrl = (key, id) => `/api/projects/${encodeURIComponent(key)}/tasks/${id}/mockup`;

/**
 * A task's mockup shown in the description: a frame that may not run scripts (the server also serves the page under a
 * sandbox policy that blocks every request), and a link that opens it in a new tab. Null for any other path.
 */
export function mockupPreview(key, path) {
  const id = MOCKUP.exec(String(path ?? ''))?.[1];
  if (!id) return null;
  const url = mockupUrl(key, id);
  return h('figure', { class: 'desc-mockup', 'data-part': 'mockup-preview' },
    h('iframe', { class: 'desc-mockup-frame', src: url, sandbox: true, loading: 'lazy', referrerpolicy: 'no-referrer', title: `Mockup of task ${id}` }),
    h('figcaption', {}, h('a', { href: url, target: '_blank', rel: 'noopener noreferrer' }, 'Open the mockup in a new tab ↗'), ' ', h('code', {}, path)));
}

/**
 * A description as Markdown (see markdown.js): built as DOM nodes, raw HTML stays text, links are http(s) only, and
 * the only images loaded are the project's stored ones, shown as square tiles that open in the viewer. A link to a
 * task's mockup (docs/design/task-<id>-mockup.html) shows the mockup itself, and a relative link to an html or image file
 * of the repository shows a preview of it when `taskId` is given (repofile.js).
 */
export function descriptionNodes(text, key, taskId = null, options = {}) {
  const images = [];
  const nodes = renderMarkdownNodes(text, {
    image: (alt, reference) => {
      const name = attachmentName(reference);
      if (name) return imageTile(key, { alt, name }, images);
      const url = trackerImageUrl(key, reference);
      return url ? imageTile(key, { alt, name: alt, url }, images) : null;
    },
    block: target => mockupPreview(key, target) ?? repoFilePreview(key, taskId, target, options),
  });
  return [h('div', { class: 'md desc-md', 'data-part': 'description' }, ...nodes)];
}

/** Why a picked file cannot be added, or null. */
export function imageProblem(file) {
  if (!IMAGE_TYPES.includes(file.type)) return 'Only PNG, JPEG, GIF or WebP images can be added.';
  if (file.size > MAX_IMAGE_BYTES) return 'The image is larger than 5 MB. Make it smaller and add it again.';
  return null;
}

/** The markdown line for an uploaded image; characters that would end the text part early are dropped. */
export function imageMarkdown(fileName, name) {
  const alt = String(fileName ?? '').replace(/\.[A-Za-z0-9]{1,5}$/, '').replace(/[[\]()\u0000-\u001f]/g, '').trim();
  return `![${alt || 'image'}](attachment:${name})`;
}

/** The text with `line` on its own line at `from`..`to`, and the caret after it. */
export function insertLine(text, from, to, line) {
  const before = text.slice(0, from);
  const after = text.slice(to);
  const lead = before && !before.endsWith('\n') ? '\n' : '';
  const tail = after.startsWith('\n') ? '' : '\n';
  const head = before + lead + line + tail;
  return { text: head + after, caret: head.length };
}

/** The files of a paste or a drop. */
function filesOf(data) {
  if (!data) return [];
  if (data.files && data.files.length) return [...data.files];
  return [...(data.items || [])].filter(i => i.kind === 'file').map(i => i.getAsFile()).filter(Boolean);
}

/**
 * Lets a description text area take images and returns the row under it: "Add image", a hint, and small previews
 * of the images the text refers to. Each image is uploaded to the project, then its reference is written at the
 * caret and the text area fires "input". `row.settled()` resolves when the uploads started so far are done, so a
 * form can wait before it saves; `row.add(files)` is what paste, drop and the picker call.
 */
export function imageInput(area, { key, send = (file) => upload(`/projects/${encodeURIComponent(key)}/attachments`, file), report = toast } = {}) {
  const status = h('span', { class: 'muted small', role: 'status' });
  const thumbs = h('div', { class: 'img-thumbs', 'data-part': 'image-previews' });
  const picker = h('input', { type: 'file', accept: IMAGE_TYPES.join(','), multiple: true, hidden: true, 'data-part': 'image-file' });
  const button = h('button', { type: 'button', class: 'sm', 'data-action': 'add-image', onclick: () => picker.click() }, 'Add image');
  const row = h('div', { class: 'img-add', 'data-part': 'image-add' },
    h('div', { class: 'row' }, button, h('span', { class: 'muted small' }, 'or paste or drop an image into the text'), status, picker),
    thumbs);

  thumbs.hidden = true;
  let shown = '';
  const refresh = () => {
    const images = imagesIn(area.value);
    const names = images.map(i => i.name).join(' ');
    if (names === shown) return; // typing must not rebuild (and reload) the previews
    shown = names;
    clear(thumbs);
    thumbs.hidden = !images.length;
    for (const image of images) thumbs.append(imageLink(key, image));
  };

  const addOne = async file => {
    const problem = imageProblem(file);
    if (problem) { report(problem, true); return; }
    try {
      const stored = await send(file);
      if (area.readOnly) return;
      const from = Number.isInteger(area.selectionStart) ? area.selectionStart : area.value.length;
      const to = Number.isInteger(area.selectionEnd) ? area.selectionEnd : from;
      const next = insertLine(area.value, from, to, imageMarkdown(file.name, stored.name));
      area.value = next.text;
      area.selectionStart = next.caret;
      area.selectionEnd = next.caret;
      area.dispatchEvent(new Event('input', { bubbles: true }));
    } catch (e) { report(e.message, true); }
  };

  let queue = Promise.resolve();
  let waiting = 0;
  // One after another, so several images land in the order they came.
  const add = files => {
    if (area.readOnly) return queue;
    for (const file of files) {
      waiting++;
      status.textContent = 'Adding the image…';
      queue = queue.then(() => addOne(file)).finally(() => { if (--waiting === 0) status.textContent = ''; refresh(); });
    }
    return queue;
  };

  area.addEventListener('paste', ev => {
    const data = ev.clipboardData;
    const files = filesOf(data).filter(f => String(f.type).startsWith('image/'));
    // Copied cells or rich text carry a picture of themselves beside the text; the text is what the person wants.
    if (!files.length || data.getData?.('text/plain')) return;
    ev.preventDefault();
    add(files);
  });
  const hasFiles = ev => [...(ev.dataTransfer?.types || [])].includes('Files');
  area.addEventListener('dragover', ev => { if (hasFiles(ev)) { ev.preventDefault(); area.classList?.add('img-drop'); } });
  area.addEventListener('dragleave', () => area.classList?.remove('img-drop'));
  area.addEventListener('drop', ev => {
    area.classList?.remove('img-drop');
    if (!hasFiles(ev)) return;
    ev.preventDefault(); // otherwise the browser leaves the page to open the file
    add(filesOf(ev.dataTransfer));
  });
  picker.addEventListener('change', () => { add([...(picker.files || [])]); picker.value = ''; });
  area.addEventListener('input', refresh);

  refresh();
  row.add = add;
  row.refresh = refresh;
  row.settled = () => queue;
  return row;
}
