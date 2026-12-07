// The in-page viewer for the images of one description: fitted image, name and "n of m", arrows and keys, a strip of
// the others, Esc or a click outside closes and focus goes back to the tile that opened it.
import { h } from './dom.js';

let open = null;

/** Opens the viewer. `images` is [{ name, alt, url }], `index` the one to show, `opener` the element to refocus. */
export function openImageViewer(images, index, opener) {
  if (open) open.close(false);
  let at = Math.max(0, Math.min(index, images.length - 1));
  const img = h('img', { class: 'iv-img', alt: '' });
  const title = h('span', { class: 'iv-title' });
  const original = h('a', { class: 'iv-original', target: '_blank', rel: 'noopener noreferrer' }, 'Open original');
  const closeButton = h('button', { type: 'button', class: 'iv-close', 'aria-label': 'Close the viewer', onclick: () => close() }, '×');
  const prev = h('button', { type: 'button', class: 'iv-nav iv-prev', 'aria-label': 'Previous image', onclick: () => go(-1) }, '‹');
  const next = h('button', { type: 'button', class: 'iv-nav iv-next', 'aria-label': 'Next image', onclick: () => go(1) }, '›');
  const thumbs = images.map((image, n) => h('button', { type: 'button', class: 'iv-thumb', 'aria-label': `Image ${n + 1}`, onclick: () => show(n) },
    h('img', { src: image.url, alt: '' })));
  const strip = h('div', { class: 'iv-strip' }, ...thumbs);
  const stage = h('div', { class: 'iv-stage' }, prev, img, next);
  const box = h('div', { class: 'iv-box', role: 'dialog', 'aria-modal': 'true', 'aria-label': 'Image viewer', 'data-part': 'image-viewer' },
    h('div', { class: 'iv-top' }, title, h('span', { class: 'iv-tools' }, original, closeButton)), stage, images.length > 1 ? strip : null);
  const overlay = h('div', { class: 'iv', onclick: ev => { if (ev.target === overlay || ev.target === stage) close(); } }, box);

  function show(n) {
    at = n;
    const image = images[at];
    img.setAttribute('src', image.url);
    img.setAttribute('alt', image.alt || 'image');
    title.textContent = `${image.alt || 'image'} · ${at + 1} of ${images.length}`;
    original.setAttribute('href', image.url);
    prev.disabled = next.disabled = images.length < 2;
    thumbs.forEach((t, k) => { t.className = 'iv-thumb' + (k === at ? ' on' : ''); if (k === at) t.setAttribute('aria-current', 'true'); else t.removeAttribute('aria-current'); });
  }
  const go = step => show((at + step + images.length) % images.length);
  const onKey = ev => {
    if (ev.key === 'Escape') { ev.preventDefault(); close(); }
    else if (ev.key === 'ArrowLeft') { ev.preventDefault(); go(-1); }
    else if (ev.key === 'ArrowRight') { ev.preventDefault(); go(1); }
    else if (ev.key === 'Tab') { // keep the focus inside the viewer
      const items = [prev, next, ...thumbs, original, closeButton].filter(e => !e.disabled);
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
  show(at);
  document.body.append(overlay);
  closeButton.focus();
  open = { close, overlay };
  return open;
}
