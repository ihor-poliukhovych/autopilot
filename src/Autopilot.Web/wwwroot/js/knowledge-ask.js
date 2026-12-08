import { api } from './api.js';
import { h, clear } from './dom.js';
import { btn } from './buttons.js';
import { renderMarkdown } from './taskedit-editor.js';

/** The kind chip of a source, as drawn in the mockup: "feature", "rule", "decision" (a decision record has the kind adr). */
const kindChip = kind => (kind === 'adr' ? 'decision' : String(kind || 'note').toLowerCase());

/** The longest question; the server refuses a longer one with 400. */
export const MAX_QUESTION = 500;

const sourceAddress = (key, path) => `#/p/${encodeURIComponent(key)}/knowledge/${encodeURIComponent(path)}`;
const QUESTION_MARK = 'M6.3 6.2a1.8 1.8 0 1 1 2.4 1.7c-.5.2-.7.6-.7 1.1M8 11.2v.1';
const SVG = 'http://www.w3.org/2000/svg';

/** The round question icon of the row in the left column (the same style as the other row icons). */
export function askIcon() {
  const svg = document.createElementNS(SVG, 'svg');
  svg.setAttribute('viewBox', '0 0 16 16');
  svg.setAttribute('width', '14');
  svg.setAttribute('height', '14');
  svg.setAttribute('aria-hidden', 'true');
  const circle = document.createElementNS(SVG, 'circle');
  for (const [k, v] of [['cx', 8], ['cy', 8], ['r', 6]]) circle.setAttribute(k, String(v));
  const path = document.createElementNS(SVG, 'path');
  path.setAttribute('d', QUESTION_MARK);
  for (const el of [circle, path]) {
    el.setAttribute('fill', 'none');
    el.setAttribute('stroke', 'currentColor');
    el.setAttribute('stroke-width', '1.2');
    el.setAttribute('stroke-linejoin', 'round');
  }
  svg.append(circle, path);
  return svg;
}

/**
 * Turns [1], [2] in the HTML of an answer into numbered cites, for the numbers of the sources only. Text only: markup, code
 * and preformatted text stay as they are.
 */
export function citeMarks(html, count) {
  let code = 0;
  return String(html).split(/(<[^>]+>)/).map(part => {
    if (part.startsWith('<')) {
      if (/^<(code|pre)[\s>]/i.test(part)) code++;
      else if (/^<\/(code|pre)>/i.test(part)) code = Math.max(0, code - 1);
      return part;
    }
    return code ? part : part.replace(/\[(\d{1,2})\]/g, (whole, n) => (Number(n) >= 1 && Number(n) <= count ? `<span class="cite">${n}</span>` : whole));
  }).join('');
}

/** What the page remembers while the Knowledge page is open: the box text and the last question with its answer. Nothing is stored. */
export function createAskMemory() {
  return { text: '', last: null, run: null, repaint: null };
}

/**
 * The Ask pane: one question to the knowledge base, answered by a read-only agent run (POST /kb/ask). `memory` keeps the
 * text, the last answer and a running question while the page is open, so a person can open a source and come back.
 * onOpen(path) opens a source in the reader, onNewEntry() starts a new entry (the no-answer bar).
 */
export function renderAsk({ view, key, memory, onOpen, onNewEntry }) {
  const heading = h('h2', { id: 'kb-ask-heading' }, 'Ask the knowledge base');
  const input = h('textarea', { id: 'kb-ask-input', class: 'kb-ask-input', rows: '2', maxlength: String(MAX_QUESTION), 'data-part': 'kb-ask-input',
    placeholder: 'For example: why does the gate build on a clean checkout?' });
  const count = h('span', { class: 'kb-ask-count', 'data-part': 'kb-ask-count' });
  const submit = btn({ label: 'Ask', kind: 'primary', attrs: { 'data-part': 'kb-ask-submit' }, onclick: () => ask() });
  const form = h('form', { class: 'kb-ask-form', onsubmit: ev => { ev.preventDefault(); ask(); } },
    h('label', { class: 'kb-ask-label', for: 'kb-ask-input' }, 'Your question'),
    input,
    h('div', { class: 'kb-ask-row' },
      h('span', { class: 'kb-ask-hint' }, 'One Sonnet run, at most 20 steps.'), count, submit));
  const result = h('div', { 'data-part': 'kb-ask-result' });
  const section = h('section', { class: 'card kb-pane', 'data-part': 'kb-ask', role: 'region', 'aria-labelledby': 'kb-ask-heading' },
    heading,
    h('p', { class: 'kb-pane-sub' }, 'An agent reads the entries and decision records and answers with its sources. It changes nothing and nothing is saved.'),
    form, result);
  clear(view).append(section);
  input.value = memory.text;
  let timer = null;

  const stopTimer = () => { if (timer !== null) { clearInterval(timer); timer = null; } };

  function syncForm() {
    const running = !!memory.run;
    count.textContent = `${input.value.length} / ${MAX_QUESTION}`;
    submit.disabled = running || !input.value.trim();
    if (running) input.setAttribute('readonly', ''); else input.removeAttribute('readonly');
    section.setAttribute('aria-busy', String(running));
  }

  function sources(list) {
    return h('div', { class: 'kb-ask-sources kb-links', 'data-part': 'kb-ask-sources' },
      h('h3', {}, `Based on ${list.length} ${list.length === 1 ? 'source' : 'sources'}`),
      h('ol', {}, list.map((s, i) => h('li', { class: 'kb-ask-src' },
        h('span', { class: 'kb-kind' }, kindChip(s.kind)),
        h('a', { href: sourceAddress(key, s.path), 'data-part': 'kb-ask-source', onclick: ev => { ev.preventDefault(); onOpen(s.path); } }, `${i + 1} · ${s.title || s.path}`),
        h('code', { class: 'kb-path' }, s.path)))));
  }

  function paintResult() {
    stopTimer();
    clear(result);
    const run = memory.run;
    if (run) {
      const label = h('span', { class: 'grow', 'data-part': 'kb-ask-seconds' });
      const say = () => { label.textContent = `Reading the knowledge base… ${Math.floor((performance.now() - run.started) / 1000)} s`; };
      say();
      timer = setInterval(say, 1000);
      timer?.unref?.();
      result.append(h('div', { class: 'kb-ask-busy', role: 'status', 'aria-live': 'polite', 'data-part': 'kb-ask-busy' },
        h('span', { class: 'spinner', 'aria-hidden': 'true' }), label,
        btn({ label: 'Cancel', attrs: { 'data-part': 'kb-ask-cancel' }, onclick: () => cancel() })));
      return;
    }
    const last = memory.last;
    if (!last) return;
    if (last.error) {
      result.append(h('div', { class: 'banner bad', role: 'alert', 'data-part': 'kb-ask-error' }, `The question was not answered: ${last.error}`));
    } else if (last.state === 'no-answer') {
      result.append(h('div', { class: 'kb-nb wait', 'data-part': 'kb-ask-none' },
        h('div', { class: 'kb-nb-txt' },
          h('b', {}, h('span', { class: 'kb-dot', 'aria-hidden': 'true' }), 'The knowledge base has no answer to this'),
          h('span', { class: 'kb-nb-why' }, 'No entry or decision record covers it. If you know the answer, add it as an entry.')),
        h('div', { class: 'kb-nb-acts' }, btn({ label: 'New entry', attrs: { 'data-part': 'kb-ask-new' }, onclick: () => onNewEntry() }))));
    } else {
      const body = h('div', { class: 'kb-body md', 'data-part': 'kb-ask-body' });
      body.innerHTML = citeMarks(renderMarkdown(last.answer), last.sources.length);
      result.append(h('div', { class: 'kb-ask-answer', 'aria-live': 'polite', 'data-part': 'kb-ask-answer' },
        h('p', { class: 'kb-ask-q' }, 'Answer to ', h('b', {}, last.question)),
        body,
        last.sources.length ? sources(last.sources) : null,
        h('p', { class: 'kb-ask-foot' }, `Answered in ${last.seconds} s · not saved: it is gone when you leave the page.`)));
    }
  }

  function paint() { syncForm(); paintResult(); }

  function cancel() {
    const run = memory.run;
    if (!run) return;
    run.controller.abort();
    memory.run = null;
    memory.repaint?.();
    input.focus?.();
  }

  async function ask() {
    const question = input.value.trim();
    if (memory.run || !question || question.length > MAX_QUESTION) return;
    const run = { question, controller: new AbortController(), started: performance.now() };
    memory.run = run;
    memory.last = null;
    memory.repaint?.();
    try {
      const data = await api('POST', `/projects/${encodeURIComponent(key)}/kb/ask`, { question }, run.controller.signal);
      if (memory.run !== run) return;
      memory.last = { question, state: data.state, answer: data.answer || '', sources: data.sources || [], seconds: data.seconds ?? 0 };
    } catch (e) {
      if (memory.run !== run || e.name === 'AbortError') return;
      memory.last = { question, error: e.message };
    }
    memory.run = null;
    memory.repaint?.();
  }

  input.addEventListener('input', () => { memory.text = input.value; syncForm(); });
  input.addEventListener('keydown', ev => {
    if (ev.key === 'Enter' && (ev.ctrlKey || ev.metaKey)) { ev.preventDefault?.(); ask(); }
  });
  section.addEventListener('keydown', ev => { if (ev.key === 'Escape' && memory.run) { ev.preventDefault?.(); cancel(); } });

  memory.repaint = paint;
  paint();
  if (!memory.run) input.focus?.();
  return { destroy() { stopTimer(); if (memory.repaint === paint) memory.repaint = null; } };
}
