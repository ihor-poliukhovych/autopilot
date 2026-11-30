import { h } from './dom.js';

let counter = 0;

/**
 * A collapsible section: a 32px header button (caps label, summary, amber dot when changed, chevron)
 * and a body. The header is a real button, so Enter and Space work. Returns the element with
 * `toggle(open?)`, `setChanged(bool)`, `setSummary(text)`, `setDisabled(bool)` and `body`.
 */
export function section({ label, summary = '', open = false, changed = false, body = null } = {}) {
  const id = `te-section-${++counter}`;
  const dot = h('span', { class: 'te-dot', 'aria-hidden': 'true' });
  const sum = h('span', { class: 'te-summary' }, summary);
  const chevron = h('span', { class: 'te-chevron', 'aria-hidden': 'true' }, '▸');
  const content = h('div', { class: 'te-body', id, role: 'region' });
  if (body) content.append(body);
  const head = h('button', { type: 'button', class: 'te-head', 'aria-expanded': 'false', 'aria-controls': id },
    h('span', { class: 'te-label' }, label), sum, dot, chevron);
  const el = h('section', { class: 'te-section' }, head, content);

  el.body = content;
  el.toggle = next => {
    const show = next === undefined ? head.getAttribute('aria-expanded') !== 'true' : !!next;
    head.setAttribute('aria-expanded', show ? 'true' : 'false');
    content.hidden = !show;
    return show;
  };
  el.setChanged = value => { dot.hidden = !value; el.isChanged = !!value; };
  el.setSummary = text => { sum.textContent = text; };
  // A disabled section stays collapsed and its header does not open it.
  el.setDisabled = value => {
    head.disabled = !!value;
    el.disabled = !!value;
    if (el.classList) el.classList.toggle('is-disabled', !!value);
    else el.className = 'te-section' + (value ? ' is-disabled' : '');
    if (value) el.toggle(false);
  };
  head.addEventListener('click', () => { if (!el.disabled) el.toggle(); });
  el.toggle(open);
  el.setChanged(changed);
  return el;
}
