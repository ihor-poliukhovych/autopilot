import { get } from './api.js';
import { h } from './dom.js';

const base = key => `/projects/${encodeURIComponent(key)}`;

/** The viewer: monospace text, wrap toggle, copy, Download and "Load earlier" for the capped chunk. */
export function logViewer({ key, taskId, dir, title, time }) {
  const pre = h('pre', { class: 'logview-text', tabindex: '0', 'data-part': 'log-text' }, 'Loading…');
  const note = h('span', { class: 'logview-note muted small', role: 'status' });
  const more = h('button', { type: 'button', class: 'link sm', 'data-action': 'log-more', hidden: true }, 'Load earlier');
  let path = null, text = '', start = 0, name = 'log.txt';

  const show = () => { pre.textContent = text || '(empty)'; more.hidden = !(start > 0); };
  const fail = e => { pre.textContent = e && e.message ? e.message : 'The log could not be read.'; };
  const load = async before => {
    const q = `${base(key)}/logs?path=${encodeURIComponent(path)}${before != null ? `&before=${before}` : ''}`;
    const c = await get(q);
    text = before != null ? c.text + text : c.text;
    start = c.start;
    name = c.name || name;
    note.textContent = start > 0 ? 'Showing the end of the log' : '';
    show();
  };

  more.addEventListener('click', () => load(start).catch(fail));
  const wrap = h('button', { type: 'button', class: 'sm', 'data-action': 'log-wrap', 'aria-pressed': 'true',
    onclick: () => { const on = wrap.getAttribute('aria-pressed') !== 'true'; wrap.setAttribute('aria-pressed', String(on)); pre.classList.toggle('nowrap', !on); } }, 'Wrap');
  const copy = h('button', { type: 'button', class: 'sm', 'data-action': 'log-copy',
    onclick: () => copyText(text, copy) }, 'Copy');
  const copyAll = h('button', { type: 'button', class: 'sm', 'data-action': 'log-copy-all',
    onclick: () => copyText(`Step: ${title || 'step'}\nTask: ${taskId}\nTime: ${time || ''}\n\n${text}`, copyAll) }, 'Copy all');
  const download = h('button', { type: 'button', class: 'sm', 'data-action': 'log-download',
    onclick: () => downloadText(text, name.replace(/\.json$/i, '.txt')) }, 'Download');
  const files = h('div', { class: 'logview-files', 'data-part': 'log-files', role: 'group', 'aria-label': 'Files of this step', hidden: true });

  const root = h('div', { class: 'logview', 'data-part': 'log-viewer', role: 'region', 'aria-label': `Log of ${title || 'step'}`, 'data-task': taskId, 'data-time': time || '' },
    h('div', { class: 'logview-bar' }, h('strong', {}, title || 'Log'), note, h('span', { class: 'grow' }), wrap, copy, copyAll, download), files, pre, more);

  const fileButtons = [];
  // The buttons that switch between the files of the step; shown only when there is more than one.
  const choose = async p => {
    path = p; text = ''; start = 0;
    for (const [fp, b] of fileButtons) b.setAttribute('aria-pressed', String(fp === p));
    pre.textContent = 'Loading…';
    await load(null);
  };
  const drawFiles = list => {
    if (!list || list.length < 2) return;
    files.hidden = false;
    for (const f of list) {
      const b = h('button', { type: 'button', class: 'sm', 'data-action': 'log-file', 'data-path': f.path, 'aria-pressed': String(f.path === path),
        onclick: () => choose(f.path).catch(fail) }, f.name);
      fileButtons.push([f.path, b]);
      files.append(b);
    }
  };

  get(`${base(key)}/logs/files?dir=${encodeURIComponent(dir)}`)
    .then(f => { if (!f.defaultPath) throw new Error('This step has no log.'); path = f.defaultPath; drawFiles(f.files); return load(null); })
    .catch(fail);
  return root;
}

function copyText(text, button) {
  const done = ok => { const old = button.textContent; button.textContent = ok ? 'Copied' : 'Not copied'; setTimeout(() => { button.textContent = old; }, 1500); };
  if (navigator.clipboard && navigator.clipboard.writeText) navigator.clipboard.writeText(text).then(() => done(true), () => done(false));
  else done(false);
}

function downloadText(text, fileName) {
  const url = URL.createObjectURL(new Blob([text], { type: 'text/plain;charset=utf-8' }));
  const a = h('a', { href: url, download: fileName });
  document.body.append(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}
