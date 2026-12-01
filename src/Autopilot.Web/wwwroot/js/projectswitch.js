// The header project switcher: a button (dot or initial, name, chevron) and a popover with the projects and,
// under a divider, a separate "Add project" button. Data rules are in projectswitchmodel.js.
import { h, clear } from './dom.js';
import { switcherItems, buttonLabel, initial, hue, showSearch, filterItems } from './projectswitchmodel.js';
import { isOpenShortcut, listKeyAction, readRecent } from './projectswitchkeys.js';

const CHEVRON = 'M3 6l5 5 5-5';

function chevron() {
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  svg.setAttribute('viewBox', '0 0 16 16');
  svg.setAttribute('width', '14');
  svg.setAttribute('height', '14');
  svg.setAttribute('aria-hidden', 'true');
  const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
  path.setAttribute('d', CHEVRON);
  path.setAttribute('fill', 'none');
  path.setAttribute('stroke', 'currentColor');
  path.setAttribute('stroke-width', '1.6');
  svg.append(path);
  return svg;
}

function mark(item) {
  const el = h('span', { class: 'ps-mark', 'aria-hidden': 'true' }, item.initial);
  el.style.setProperty('--ps-hue', String(item.hue));
  return el;
}

/** host: the element to fill. onPick(key) and onAdd() navigate. Returns { update(projects, currentKey) }. */
export function projectSwitch(host, { onPick, onAdd }) {
  let projects = [];
  let current = null;
  let query = '';
  const listId = 'project-switch-list';
  const button = h('button', { type: 'button', class: 'ps-btn', 'aria-haspopup': 'dialog', 'aria-expanded': 'false', 'aria-controls': listId, 'aria-label': 'Project' });
  const pop = h('div', { class: 'ps-pop', role: 'dialog', 'aria-label': 'Projects', hidden: true });
  host.append(button, pop);

  const isOpen = () => !pop.hidden;
  function close(focus = true) {
    if (!isOpen()) return;
    pop.hidden = true;
    button.setAttribute('aria-expanded', 'false');
    document.removeEventListener('mousedown', outside, true);
    if (focus) button.focus();
  }
  function outside(e) { if (!host.contains(e.target)) close(false); }
  function open() {
    draw();
    pop.hidden = false;
    button.setAttribute('aria-expanded', 'true');
    document.addEventListener('mousedown', outside, true);
    (pop.querySelector('[aria-selected="true"]') ?? pop.querySelector('[role="option"]') ?? pop.querySelector('.ps-add'))?.focus();
  }

  function draw() {
    const all = switcherItems(projects, current, readRecent(localStorage));
    const searchable = showSearch(all.length);
    if (!searchable) query = '';
    const items = filterItems(all, query);
    const search = searchable
      ? h('input', {
        type: 'search', class: 'ps-search', placeholder: 'Search projects', 'aria-label': 'Search projects', value: query,
        oninput: (e) => { query = e.target.value; redrawList(); },
        onkeydown: (e) => {
          if (e.key === 'ArrowDown') { e.preventDefault(); e.stopPropagation(); pop.querySelector('[role="option"]')?.focus(); }
          else if (e.key === 'Enter') {
            e.preventDefault(); e.stopPropagation();
            const first = pop.querySelector('[role="option"]');
            if (first) { close(false); onPick(first.dataset.key); }
          }
        },
      })
      : null;
    const list = h('ul', { class: 'ps-list', id: listId, role: 'listbox', 'aria-label': 'Projects' },
      items.map((it) => h('li', {
        role: 'option', class: 'ps-row', tabindex: '-1', 'aria-selected': it.current ? 'true' : 'false', 'data-key': it.key,
        onclick: () => { close(false); onPick(it.key); },
        onkeydown: (e) => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); close(false); onPick(it.key); } },
      }, mark(it), h('span', { class: 'ps-name' }, it.name), h('span', { class: 'ps-check', 'aria-hidden': 'true' }, it.current ? '✓' : ''))));
    const add = h('button', { type: 'button', class: 'ps-add', onclick: () => { close(false); onAdd(); } }, '+ Add project');
    clear(pop);
    if (search) pop.append(search);
    pop.append(list, h('hr', { class: 'ps-divider' }), add);
  }

  // Typing redraws only the list, so the search field keeps focus.
  function redrawList() {
    const old = pop.querySelector('.ps-list');
    const field = pop.querySelector('.ps-search');
    draw();
    const fresh = pop.querySelector('.ps-search');
    if (old && field && fresh) { fresh.focus(); fresh.setSelectionRange(query.length, query.length); }
  }

  function drawButton() {
    const cur = projects.find((p) => p.key === current);
    const dot = cur ? h('span', { class: 'ps-mark', 'aria-hidden': 'true' }, initial(cur)) : null;
    if (dot) dot.style.setProperty('--ps-hue', String(hue(cur.key)));
    clear(button).append(dot, h('span', { class: 'ps-label' }, buttonLabel(projects, current)), chevron());
  }

  button.addEventListener('click', () => (isOpen() ? close() : open()));
  document.addEventListener('keydown', (e) => {
    if (isOpenShortcut(e)) { e.preventDefault(); if (isOpen()) close(); else open(); }
  });
  host.addEventListener('keydown', (e) => {
    if (!isOpen()) return;
    const rows = [...pop.querySelectorAll('[role="option"]')];
    const add = pop.querySelector('.ps-add');
    const at = rows.indexOf(document.activeElement);
    const act = listKeyAction(e.key, at, rows.length);
    if (!act) return;
    if (act.close) { e.stopPropagation(); e.preventDefault(); close(); return; }
    if (e.target === add || e.target === button) return;
    e.preventDefault();
    if (act.move !== undefined) rows[act.move].focus();
    else if (act.pick !== undefined) { close(false); onPick(rows[act.pick].dataset.key); }
  });

  return {
    update(list, key) {
      projects = list ?? [];
      current = key ?? null;
      drawButton();
      if (isOpen()) draw();
    },
  };
}
