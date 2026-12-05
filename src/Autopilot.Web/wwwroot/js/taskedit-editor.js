import { h } from './dom.js';
import { attachmentName, attachmentUrl, imageInput } from './attachments.js';
import { HelperBar, ReadStrip } from './taskedit-lines.js';
import { lockIcon } from './taskedit-lock.js';

/** Escapes &, <, >, " and ' so the text can never become live HTML. */
export function escapeHtml(text) {
  return String(text ?? '')
    .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;').replace(/'/g, '&#39;');
}

// Only these link targets become anchors. Everything else (javascript:, data:, ...) stays plain text.
const SAFE_URL = /^(https?:\/\/|mailto:|\/(?!\/)|#)/i;

function inline(s, project) {
  // Code spans and link tags are held back as placeholders (NUL is stripped from the source, so they cannot collide),
  // so emphasis only ever touches visible text, never a URL or code.
  const held = [];
  const hold = html => `\u0000${held.push(html) - 1}\u0000`;
  s = s.replace(/`([^`\n]+)`/g, (_, c) => hold(`<code>${c}</code>`));
  // Only an image stored in the project is loaded. A remote one is a link the person may open; it is never fetched here.
  s = s.replace(/!\[([^\]\n]*)\]\(([^)\s]+)\)/g, (m, alt, url) => {
    const name = project ? attachmentName(url) : null;
    if (name) return hold(`<img src="${attachmentUrl(project, name)}" alt="${alt || 'image'}" loading="lazy">`);
    return /^https?:\/\//i.test(url) ? hold(`<a href="${url}" rel="noopener noreferrer" target="_blank">${alt || 'image'}</a>`) : m;
  });
  s = s.replace(/\[([^\]\n]+)\]\(([^)\s]+)\)/g, (m, label, url) =>
    SAFE_URL.test(url) ? `${hold(`<a href="${url}" rel="noopener noreferrer" target="_blank">`)}${label}</a>` : m);
  s = s.replace(/\*\*([^*\n]+)\*\*/g, '<strong>$1</strong>')
    .replace(/__([^_\n]+)__/g, '<strong>$1</strong>')
    .replace(/(^|[^*\w])\*([^*\n]+)\*(?!\*)/g, '$1<em>$2</em>')
    .replace(/(^|[^_\w])_([^_\n]+)_(?![_\w])/g, '$1<em>$2</em>');
  return s.replace(/\u0000(\d+)\u0000/g, (_, i) => held[Number(i)]);
}

// The separator row under a table head: |---|:--:|, outer pipes optional.
const TABLE_RULE = /^\s*\|?\s*:?-+:?\s*(\|\s*:?-+:?\s*)*\|?\s*$/;
/** The cells of one table row: split on pipes that are not escaped, without the empty cells the outer pipes make. */
function tableCells(line) {
  return line.trim().replace(/^\|/, '').replace(/(?<!\\)\|$/, '').split(/(?<!\\)\|/).map(c => c.trim().replace(/\\\|/g, '|'));
}

/**
 * Markdown to HTML. All HTML in the input is escaped first, markdown is applied to the escaped text after that,
 * so the result only holds tags this function writes itself. Supports headings, bold, italic, inline code,
 * code blocks, lists, tables, links (http, https, mailto, relative), paragraphs and, with `project`, the images stored in
 * that project (![text](attachment:name)).
 */
export function renderMarkdown(source, { project } = {}) {
  const lines = escapeHtml(String(source ?? '').replace(/\u0000/g, '').replace(/\r\n?/g, '\n')).split('\n');
  const out = [];
  let para = [];
  let list = null;
  const flushPara = () => { if (para.length) out.push(`<p>${inline(para.join('\n'), project)}</p>`); para = []; };
  const flushList = () => { if (list) out.push(`<${list.tag}>${list.items.map(i => `<li>${inline(i, project)}</li>`).join('')}</${list.tag}>`); list = null; };
  for (let i = 0; i < lines.length; i++) {
    const line = lines[i];
    if (/^\s*```/.test(line)) {
      flushPara(); flushList();
      const code = [];
      i++;
      while (i < lines.length && !/^\s*```/.test(lines[i])) code.push(lines[i++]);
      out.push(`<pre><code>${code.join('\n')}</code></pre>`);
      continue;
    }
    // A table: a row with pipes, the separator row, then body rows while the lines hold a pipe.
    if (line.includes('|') && i + 1 < lines.length && lines[i + 1].includes('|') && TABLE_RULE.test(lines[i + 1])) {
      flushPara(); flushList();
      const heads = tableCells(line);
      const row = (cells, tag) => `<tr>${heads.map((_, k) => `<${tag}>${inline(cells[k] ?? '', project)}</${tag}>`).join('')}</tr>`;
      const body = [];
      for (i += 2; i < lines.length && lines[i].includes('|') && lines[i].trim(); i++) body.push(row(tableCells(lines[i]), 'td'));
      i--;
      out.push(`<table><thead>${row(heads, 'th')}</thead><tbody>${body.join('')}</tbody></table>`);
      continue;
    }
    const head = /^(#{1,6})\s+(.*)$/.exec(line);
    const item = /^\s*([-*+]|\d+\.)\s+(.*)$/.exec(line);
    if (head) { flushPara(); flushList(); out.push(`<h${head[1].length}>${inline(head[2], project)}</h${head[1].length}>`); }
    else if (item) {
      flushPara();
      const tag = /\d/.test(item[1]) ? 'ol' : 'ul';
      if (list && list.tag !== tag) flushList();
      list ||= { tag, items: [] };
      list.items.push(item[2]);
    } else if (!line.trim()) { flushPara(); flushList(); }
    else { flushList(); para.push(line); }
  }
  flushPara(); flushList();
  return out.join('\n');
}

/**
 * Markdown text editor: a textarea that grows with its text and a Write / Preview switch.
 * Edits go to the change store entry 'text'. In read-only mode (tracker projects) the textarea cannot be edited,
 * the preview still works. No helper bar unless `helper` is given: { getPanel, onFocusPaths } adds the helper bar
 * and the 'Read from the text' strip (taskedit-lines.js); `getPanel()` returns the side-panel chips to compare with.
 * With `project` (its key) the preview shows the project's images and, unless read only, the text area takes new ones.
 */
export function TextEditor({ store, readOnly = false, value, helper, project } = {}) {
  const initial = value ?? (store ? store.get('text') : '') ?? '';
  const area = h('textarea', { class: 'te-textarea mono', rows: 28, spellcheck: 'false', 'aria-label': 'Task text' });
  area.value = String(initial);
  if (readOnly) { area.readOnly = true; area.setAttribute('readonly', ''); }
  const preview = h('div', { class: 'te-preview md', 'data-part': 'te-preview' });
  preview.hidden = true;

  const grow = () => {
    if (!area.style) return;
    area.style.height = 'auto';
    if (area.scrollHeight) area.style.height = `${area.scrollHeight + 2}px`;
  };
  // The element is not in the page yet when this runs (scrollHeight is 0), so measure again after mount and on width changes.
  if (typeof requestAnimationFrame === 'function') requestAnimationFrame(grow);
  if (typeof ResizeObserver === 'function') {
    let width = -1;
    new ResizeObserver(() => { if (area.clientWidth !== width) { width = area.clientWidth; grow(); } }).observe(area);
  }
  const tab = (label, mode) => h('button', { type: 'button', class: 'te-mode', 'data-mode': mode, role: 'tab', onclick: () => show(mode) }, label);
  const write = tab('Write', 'write');
  const view = tab('Preview', 'preview');
  const bar = h('div', { class: 'te-modes', role: 'tablist' }, write, view, readOnly ? lockIcon('te-text-lock') : null);
  if (readOnly) area.className += ' is-locked';
  let helperBar = null;
  let readStrip = null;
  if (helper) {
    helperBar = HelperBar({
      readOnly,
      onFocusPaths: helper.onFocusPaths,
      getText: () => area.value,
      getCursor: () => (Number.isInteger(area.selectionStart) ? area.selectionStart : area.value.length),
      apply: (text, cursor, changed) => {
        if (changed) { area.value = text; grow(); if (store) store.set('text', text); readStrip.update(text); }
        if (typeof area.focus === 'function') area.focus();
        if (typeof area.setSelectionRange === 'function') area.setSelectionRange(cursor, cursor);
        else { area.selectionStart = cursor; area.selectionEnd = cursor; }
      },
    });
    readStrip = ReadStrip({ getPanel: helper.getPanel });
    readStrip.update(area.value);
  }
  const images = project && !readOnly ? imageInput(area, { key: project }) : null;
  const render = text => renderMarkdown(text, { project });
  const el = h('div', { class: 'te-editor' }, bar, helperBar, area, preview, images, readStrip);

  let mode = 'write';
  function show(next) {
    mode = next;
    const previewing = next === 'preview';
    if (previewing) preview.innerHTML = render(area.value);
    if (images) images.hidden = previewing;
    area.hidden = previewing;
    preview.hidden = !previewing;
    write.setAttribute('aria-selected', String(!previewing));
    view.setAttribute('aria-selected', String(previewing));
    if (!previewing) grow();
  }

  area.addEventListener('input', () => {
    if (readOnly) { area.value = String((store ? store.get('text') : initial) ?? ''); return; }
    grow();
    if (store && !readOnly) store.set('text', area.value);
    readStrip?.update(area.value);
  });
  if (store) {
    store.subscribe(() => {
      const v = store.get('text');
      if (typeof v === 'string' && v !== area.value) {
        area.value = v;
        grow();
        if (mode === 'preview') preview.innerHTML = render(v);
        images?.refresh();
      }
      // Chips may have changed too, so the strip is redrawn on every store change.
      readStrip?.update(area.value);
    });
  }

  el.helperBar = helperBar;
  el.images = images;
  el.readStrip = readStrip;
  el.refreshRead = () => readStrip?.update(area.value);
  el.textarea = area;
  el.preview = preview;
  el.show = show;
  el.getMode = () => mode;
  el.getText = () => area.value;
  el.setText = text => { area.value = String(text ?? ''); grow(); if (mode === 'preview') preview.innerHTML = render(area.value); images?.refresh(); readStrip?.update(area.value); };
  show('write');
  return el;
}
