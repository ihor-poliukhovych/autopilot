// The header project switcher: a button (dot or initial, name, chevron) and a popover with the projects and,
// under a divider, a separate "Add project" button. Data rules are in projectswitchmodel.js.
import { h, clear, put } from './dom.js';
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

// A small icon for where the tasks come from: a checklist (local tasks) or a cloud (Azure DevOps).
function sourceIcon(source) {
  const azure = source === 'azure';
  const label = azure ? 'Azure DevOps' : 'Local tasks';
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  svg.setAttribute('viewBox', '0 0 16 16');
  svg.setAttribute('width', '14');
  svg.setAttribute('height', '14');
  svg.setAttribute('role', 'img');
  svg.setAttribute('aria-label', label);
  const title = document.createElementNS('http://www.w3.org/2000/svg', 'title');
  title.textContent = label;
  const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
  path.setAttribute('d', azure ? 'M4.5 12.5a3 3 0 0 1-.4-6 4 4 0 0 1 7.6-.5 3.3 3.3 0 0 1 .3 6.5z' : 'M3 4.5h10M3 8h10M3 11.5h6');
  path.setAttribute('fill', 'none');
  path.setAttribute('stroke', 'currentColor');
  path.setAttribute('stroke-width', '1.4');
  path.setAttribute('stroke-linecap', 'round');
  svg.append(title, path);
  const wrap = h('span', { class: `ps-source ps-source-${source}` });
  wrap.append(svg);
  return wrap;
}

// Inbox items waiting for a person, and tasks the pool runs now.
function counters(it) {
  // Before the counts are read: a dot-free loading state with a loading label, not "0 waiting".
  if (it.loading) {
    return h('span', { class: 'ps-counts' },
      h('span', { class: 'ps-count ps-inbox loading', title: 'Counting what waits in the Inbox…', 'aria-label': 'Inbox count is loading' }, '…'),
      h('span', { class: 'ps-count ps-running loading', title: 'Counting what runs now…', 'aria-label': 'Running count is loading' }, '…'));
  }
  return h('span', { class: 'ps-counts' },
    h('span', { class: `ps-count ps-inbox${it.inbox ? ' has' : ''}`, title: `${it.inbox} waiting in the Inbox`, 'aria-label': `${it.inbox} waiting in the Inbox` }, String(it.inbox)),
    h('span', { class: `ps-count ps-running${it.running ? ' has' : ''}`, title: `${it.running} running now`, 'aria-label': `${it.running} running now` }, String(it.running)));
}

// A short visible key to the icons and the two counts of every row.
function legend() {
  return h('div', { class: 'ps-legend', 'data-part': 'ps-legend' },
    h('span', {}, sourceIcon('local'), ' local tasks'), h('span', {}, sourceIcon('azure'), ' Azure DevOps'),
    h('span', {}, h('span', { class: 'ps-count has ps-inbox' }, 'n'), ' waiting in the Inbox'), h('span', {}, h('span', { class: 'ps-count has ps-running' }, 'n'), ' running now'));
}

// Phone width (task 662): the theme button and Feedback leave the header and sit at the end of this menu (CSS shows them there only).
function phoneExtras(close) {
  const theme = document.getElementById?.('theme-toggle');
  const feedback = document.getElementById?.('feedback-btn');
  if (!theme && !feedback) return null;
  const next = theme?.dataset.theme === 'dark' ? 'light' : 'dark';
  return h('div', { class: 'ps-extras', 'data-part': 'ps-extras' },
    h('hr', { class: 'ps-divider' }),
    theme ? h('button', { type: 'button', class: 'ps-extra', onclick: () => { theme.click(); close(false); } }, `Switch to ${next} theme`) : null,
    feedback ? h('button', { type: 'button', class: 'ps-extra', onclick: () => { close(false); feedback.click(); } }, 'Feedback') : null);
}

/** host: the element to fill. onPick(key) and onAdd() navigate; loadCounts(key) gives { inbox, running }. Returns { update(projects, currentKey) }. */
export function projectSwitch(host, { onPick, onAdd, loadCounts }) {
  let projects = [];
  let counts = {};
  // Each project's count redraws the rows as it arrives, so one slow project (a tracker call that takes long)
  // does not keep the other rows on the loading placeholder. Counts that arrive together share one redraw.
  let redrawQueued = false;
  function queueRedraw() {
    if (redrawQueued) return;
    redrawQueued = true;
    queueMicrotask(() => { redrawQueued = false; if (isOpen()) redrawKeepingFocus(); });
  }
  function readCounts() {
    if (!loadCounts) return;
    for (const p of projects) {
      (async () => {
        try { counts[p.key] = await loadCounts(p.key); } catch { return; /* keep the last count */ }
        queueRedraw();
      })();
    }
  }
  function redrawKeepingFocus() {
    const key = document.activeElement?.dataset?.key;
    const field = document.activeElement?.classList?.contains('ps-search');
    if (field) { redrawList(); return; }
    draw();
    if (key) pop.querySelector(`[data-key="${CSS.escape(key)}"]`)?.focus();
  }
  let current = null;
  let query = '';
  const listId = 'project-switch-list';
  const button = h('button', { type: 'button', class: 'hc ps-btn', 'aria-haspopup': 'dialog', 'aria-expanded': 'false', 'aria-controls': listId, 'aria-label': 'Project' });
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
    readCounts();
  }

  function draw() {
    const all = switcherItems(projects, current, readRecent(localStorage), counts);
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
      }, mark(it), h('span', { class: 'ps-name' }, it.name), sourceIcon(it.source), counters(it),
      h('span', { class: 'ps-check', 'aria-hidden': 'true' }, it.current ? '✓' : ''))));
    const add = h('button', { type: 'button', class: 'ps-add', onclick: () => { close(false); onAdd(); } }, '+ Add project');
    clear(pop);
    if (search) pop.append(search);
    put(pop, list, legend(), h('hr', { class: 'ps-divider' }), add, phoneExtras(close));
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
    put(clear(button), dot, h('span', { class: 'ps-label' }, buttonLabel(projects, current)), chevron());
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
