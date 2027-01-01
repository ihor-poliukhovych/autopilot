// Markdown to DOM nodes, for task descriptions. Nothing here touches innerHTML: text becomes text nodes, so raw HTML in
// the source stays visible as text. Links are only http and https; an image is only what `image()` returns for a stored
// attachment, so no remote address is ever loaded. A link that `block()` turns into an Element (a task's mockup preview)
// stands as a block of its own.
import { h } from './dom.js';

/** The URL when it is http or https, else null. */
export function safeHref(text) {
  try {
    const url = new URL(text);
    return url.protocol === 'http:' || url.protocol === 'https:' ? url.href : null;
  } catch { return null; }
}

// A label and an address have a length limit, so a line with many brackets is still read quickly; a longer one stays text.
const TOKEN = new RegExp([
  '`([^`\\n]+)`',                               // 1 code
  '!\\[([^[\\]\\n]{0,1000})\\]\\(([^)\\s]{1,2048})\\)', // 2,3 image
  '\\[([^[\\]\\n]{1,1000})\\]\\(([^)\\s]{1,2048})\\)',  // 4,5 link
  '\\*\\*([^*\\n]+)\\*\\*',                     // 6 bold
  '__([^_\\n]+)__',                             // 7 bold
  '(?<![*\\w])\\*([^*\\s](?:[^*\\n]*[^*\\s])?)\\*(?!\\*)', // 8 italic
  '(?<![_\\w])_([^_\\s](?:[^_\\n]*[^_\\s])?)_(?![_\\w])',  // 9 italic
].join('|'), 'g');

/** Inline items: strings, Elements, { image } markers for the stored images (grouped by the caller) and { block } markers. */
function inline(text, ctx, inLink = false) {
  const out = [];
  let at = 0;
  const push = item => { out.push(item); };
  for (const m of text.matchAll(TOKEN)) {
    if (m.index > at) push(text.slice(at, m.index));
    at = m.index + m[0].length;
    if (m[1] !== undefined) push(h('code', {}, m[1]));
    else if (m[3] !== undefined) {
      const tile = ctx.image ? ctx.image(m[2], m[3]) : null;
      const href = safeHref(m[3]);
      if (tile) push({ image: tile });
      else if (href && ctx.noLinks) push(m[2] || 'image');
      else if (href && !inLink) push(h('a', { href, target: '_blank', rel: 'noopener noreferrer' }, m[2] || 'image')); // a remote image is a link, never fetched
      else push(m[0]);
    } else if (m[5] !== undefined) {
      const href = safeHref(m[5]);
      const own = !href && !inLink && ctx.block ? ctx.block(m[5]) : null;
      if (own) push({ block: own });
      else if (href && ctx.noLinks) push(...flat(inline(m[4], ctx, true)));
      else if (href && !inLink) push(h('a', { href, target: '_blank', rel: 'noopener noreferrer' }, ...flat(inline(m[4], ctx, true))));
      else push(m[0]);
    } else if (m[6] !== undefined || m[7] !== undefined) push(h('strong', {}, ...flat(inline(m[6] ?? m[7], ctx, inLink))));
    else push(h('em', {}, ...flat(inline(m[8] ?? m[9], ctx, inLink))));
  }
  if (at < text.length) push(text.slice(at));
  return out;
}

// Nested inline output keeps only nodes and text (an image inside bold or a link label is shown as its text).
const flat = items => items.map(i => (i && (i.image || i.block) ? '' : i));

const blank = item => typeof item === 'string' && !item.trim();
const grid = tiles => h('div', { class: 'desc-grid', 'data-part': 'image-grid' }, ...tiles);

/** Items to nodes: neighbouring images (only whitespace between them) become one even grid. */
function settle(items) {
  const out = [];
  let run = null;
  let gap = [];
  for (const item of items) {
    if (item && item.image) { (run ||= []).push(item.image); gap = []; }
    else if (item && item.block) { if (run) { out.push(grid(run)); run = null; } gap = []; out.push(item.block); }
    else if (run && blank(item)) gap.push(item);
    else { if (run) { out.push(grid(run)); run = null; } out.push(...gap, item); gap = []; }
  }
  if (run) out.push(grid(run));
  return out;
}

const isGrid = n => n && n.className === 'desc-grid';
const isBlock = n => isGrid(n) || (n && typeof n.className === 'string' && n.className.split(' ').includes('desc-mockup'));

/** Text around a grid goes in `tag`; a grid is a block of its own. */
function block(tag, items, attrs = {}) {
  const nodes = settle(items);
  const out = [];
  let text = [];
  const flush = () => {
    if (text.some(n => !blank(n))) out.push(h(tag, attrs, text));
    text = [];
  };
  for (const n of nodes) { if (isBlock(n)) { flush(); out.push(n); } else text.push(n); }
  flush();
  return out;
}

const RULE = /^\s*([-*_])(\s*\1){2,}\s*$/;
export const FENCE = /^\s*(```|~~~)/; // also splits a description into its sections (descsections.js)
const HEAD = /^(#{1,6})\s+(\S.*)?$/; // the closing #s are cut off by headText
const ITEM = /^\s*([-*+]|\d+[.)])\s+(.*)$/;
const QUOTE = /^\s*>\s?(.*)$/;
const DIVIDER = /^(\|\s*)?:?-+:?\s*(\|\s*:?-+:?\s*)*\|?$/; // tested on the trimmed line
const isDivider = line => DIVIDER.test(line.trim());
const headText = text => (text ?? '').trimEnd().replace(/(?<!#)#+$/, '').trimEnd();

/** The cells of a table row: split on a `|` that is not escaped, outer bars dropped. */
function cells(line) {
  let text = line.trim();
  if (text.startsWith('|')) text = text.slice(1);
  if (text.endsWith('|') && !text.endsWith('\\|')) text = text.slice(0, -1);
  return text.split(/(?<!\\)\|/).map(c => c.replace(/\\\|/g, '|').trim());
}

const MAX_COLUMNS = 64;
const MAX_CELLS = 10000;
const MAX_QUOTES = 20; // block quotes inside each other; a deeper one is text

/** A table starts at a row with a bar, followed by a divider row with the same number of columns (a wider one stays text). */
const startsTable = (lines, i) => lines[i].includes('|') && i + 1 < lines.length && lines[i + 1].includes('|')
  && isDivider(lines[i + 1]) && cells(lines[i]).length <= MAX_COLUMNS && cells(lines[i]).length === cells(lines[i + 1]).length;

/** One line of inline markdown (code, bold, italics, http(s) links) as nodes, with no block: "2. x" stays text, not a list. `links: false` as below. */
export function renderInlineNodes(source, { links = true } = {}) {
  return flat(inline(String(source ?? '').replace(/\u0000/g, ''), { noLinks: !links }));
}

/**
 * The nodes of a markdown text: headings, paragraphs, bold, italics, inline code, code blocks, bullet and numbered
 * lists, tables (inline markdown in the cells; a wide table scrolls in its own box), block quotes, rules and http(s)
 * links. `image(alt, name)` may return an Element for a stored attachment image
 * (or null: then the reference is shown as written). `block(target)` may return an Element for a link whose target is
 * not http(s), shown as a block in place of the link (or null: the link is shown as written). `links: false` shows the
 * text of a link and no link. Returns an array of nodes.
 */
export function renderMarkdownNodes(source, { image, block: own, links = true } = {}, depth = 0) {
  const ctx = { image, block: own, noLinks: !links };
  const lines = String(source ?? '').replace(/\u0000/g, '').replace(/\r\n?|[\u2028\u2029]/g, '\n').split('\n');
  const out = [];
  const add = nodes => {
    for (const n of nodes) {
      const last = out[out.length - 1];
      if (isGrid(n) && isGrid(last)) last.append(...n.childNodes ?? n.children); // images split by blank lines stay one grid
      else out.push(n);
    }
  };
  let para = [];
  let list = null;
  const flushPara = () => { if (para.length) add(block('p', inline(para.join('\n'), ctx))); para = []; };
  const flushList = () => {
    if (!list) return;
    add([h(list.tag, list.tag === 'ol' && list.start !== 1 ? { start: list.start } : {}, list.items.map(i => h('li', {}, settle(inline(i, ctx)))))]);
    list = null;
  };
  const flush = () => { flushPara(); flushList(); };

  for (let i = 0; i < lines.length; i++) {
    const line = lines[i];
    if (FENCE.test(line)) {
      flush();
      const code = [];
      i++;
      while (i < lines.length && !FENCE.test(lines[i])) code.push(lines[i++]);
      add([h('pre', {}, h('code', {}, code.join('\n')))]);
      continue;
    }
    if (startsTable(lines, i)) {
      flush();
      // A cell is drawn with no image and no block handler: a reference to an image or a mockup stays as written.
      const cell = (tag, text) => h(tag, {}, ...flat(inline(text, { noLinks: ctx.noLinks })));
      const heads = cells(line);
      const rows = [];
      let drawn = 0;
      i += 2;
      while (i < lines.length && lines[i].trim() && lines[i].includes('|')) {
        const row = cells(lines[i]).slice(0, heads.length); // only the cells the row has, so the table is never larger than its text
        if (drawn + row.length > MAX_CELLS) break; // the other rows stay text
        drawn += row.length;
        rows.push(h('tr', {}, row.map(t => cell('td', t))));
        i++;
      }
      i--;
      add([h('div', { class: 'md-table-wrap', 'data-part': 'md-table' },
        h('table', {}, h('thead', {}, h('tr', {}, heads.map(t => cell('th', t)))), h('tbody', {}, rows)))]);
      continue;
    }
    const head = HEAD.exec(line);
    const quote = depth < MAX_QUOTES ? QUOTE.exec(line) : null;
    const item = ITEM.exec(line);
    if (!line.trim()) flush();
    else if (RULE.test(line)) { flush(); add([h('hr')]); }
    else if (head) { flush(); add([h(`h${head[1].length}`, {}, ...settle(inline(headText(head[2]), ctx)))]); }
    else if (quote) {
      flush();
      const body = [quote[1]];
      while (i + 1 < lines.length && QUOTE.test(lines[i + 1])) body.push(QUOTE.exec(lines[++i])[1]);
      add([h('blockquote', {}, renderMarkdownNodes(body.join('\n'), { image, block: own, links: !ctx.noLinks }, depth + 1))]);
    } else if (item) {
      flushPara();
      const tag = /\d/.test(item[1]) ? 'ol' : 'ul';
      if (list && list.tag !== tag) flushList();
      list ||= { tag, items: [], start: tag === 'ol' ? Number.parseInt(item[1], 10) : 1 };
      list.items.push(item[2]);
    } else { flushList(); para.push(line); }
  }
  flush();
  return out;
}
