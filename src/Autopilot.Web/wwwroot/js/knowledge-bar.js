import { get } from './api.js';
import { h, clear, toast } from './dom.js';
import { btn } from './buttons.js';
import { pendingNote, pendingLabel } from './kb-updates.js';

/**
 * The bar of the Knowledge page and its pending list: counts on the left (entries, proposals that wait, changes pending in
 * the pull request) and the list of the pending files with the one button that asks the pull request host again.
 * `page` is the page's state; `phone()` tells the phone layout; `proposalsCount` is the count in the left column's row.
 * `applyTree`, `paintTree`, `paintRight` and `focusProposals` are the page's own steps that "Check again" ends with.
 */
export function createBar({ base, page, phone, announce, proposalsCount, applyTree, paintTree, paintRight, focusProposals }) {
  const count = h('span', { 'data-part': 'kb-count' });
  const waiting = h('span', { class: 'hot', 'data-part': 'kb-waiting' });
  waiting.hidden = true;
  const pendingList = h('div', { class: 'kb-pending-list', id: 'kb-pending-list', 'data-part': 'kb-pending-box' });
  pendingList.hidden = true;
  // The list: the files, then a row that asks the pull request host again (reads never do). The row is built once, so
  // the button keeps the focus while the files above it are redrawn. aria-disabled, not disabled, for the same reason.
  const pendingFiles = h('div', {});
  const checkBtn = btn({ label: 'Check the pull request again', attrs: { 'data-part': 'kb-pending-refresh' }, onclick: () => checkPending() });
  const checkedLine = h('span', { class: 'kb-pending-checked', 'data-part': 'kb-pending-checked' });
  pendingList.append(pendingFiles, h('div', { class: 'kb-pending-act' }, checkBtn, checkedLine));
  let checking = false;
  const pendingBtn = h('button', { type: 'button', class: 'kb-pending-btn', 'data-part': 'kb-pending-btn', 'aria-expanded': 'false', 'aria-controls': 'kb-pending-list',
    onclick: () => { pendingList.hidden = !pendingList.hidden; pendingBtn.setAttribute('aria-expanded', String(!pendingList.hidden)); } });
  pendingBtn.hidden = true;

  // The number of proposals that wait: the bar, the proposals row.
  function showWaiting(n) {
    proposalsCount.textContent = n ? String(n) : '';
    proposalsCount.hidden = !n;
    waiting.hidden = !n;
    clear(waiting);
    if (n) waiting.append(h('b', {}, String(n)), ` ${n === 1 ? 'proposal waits' : 'proposals wait'} for you`);
  }

  // The line next to the check button: when git was read, or that the host was just asked.
  function checkedText() {
    if (page.checked) return 'Checked just now';
    const at = page.viewAt ? new Date(page.viewAt) : null;
    if (!at || Number.isNaN(at.getTime())) return '';
    const two = n => String(n).padStart(2, '0');
    const read = `Read from git at ${two(at.getHours())}:${two(at.getMinutes())}.`;
    return phone() ? read : `${read} Merged or closed pull requests show after a save or a check.`;
  }

  // Until the first tree answer: a line in the bar.
  function paintLoading() {
    count.className = 'muted';
    count.textContent = 'Loading the knowledge base…';
    showWaiting(0);
  }

  // The bar and the pending list for the tree answer the page holds.
  function paint() {
    count.className = '';
    clear(count).append(h('b', {}, String(page.entries.length)), ` ${page.entries.length === 1 ? 'entry' : 'entries'}`);
    const files = page.pending?.files?.length || 0;
    pendingBtn.hidden = !files;
    pendingBtn.textContent = files ? `${files} ${files === 1 ? 'change' : 'changes'} ${pendingLabel(page.pending).replace(/^Pending/, 'pending')} ▾` : '';
    // On a phone the toggle keeps a touch-sized hit area and the check button fills the list.
    pendingBtn.style.cssText = files && phone() ? 'display: inline-flex; align-items: center; min-height: var(--h-touch)' : '';
    checkBtn.style.cssText = phone() ? 'flex: 1 1 100%' : '';
    checkedLine.textContent = checkedText();
    clear(pendingFiles);
    const note = pendingNote(page.pending);
    if (note) pendingFiles.append(note);
    else {
      pendingList.hidden = true;
      pendingBtn.setAttribute('aria-expanded', 'false');
    }
  }

  // "Check the pull request again": the one read that asks the pull request host.
  async function checkPending() {
    if (checking) return;
    checking = true;
    const number = page.pending?.number;
    checkBtn.setAttribute('aria-disabled', 'true');
    checkBtn.setAttribute('aria-busy', 'true');
    clear(checkBtn).append(h('span', { class: 'spinner', 'aria-hidden': 'true' }), 'Checking the pull request…');
    try {
      applyTree(await get(`${base}/tree?refresh=true`));
      page.checked = true;
      paintTree();
      if (!page.pending) {
        // The open entry loses its "A change waits" bar too; an editor is left alone.
        if (page.mode === 'read' && page.selected) await paintRight();
        announce.textContent = `${number ? `PR #${number}` : 'The pull request'} is merged or closed; nothing is pending`;
        focusProposals();
      }
    } catch (e) {
      toast(e.message, true);
    } finally {
      checking = false;
      checkBtn.removeAttribute('aria-disabled');
      checkBtn.removeAttribute('aria-busy');
      checkBtn.textContent = 'Check the pull request again';
    }
  }

  return { count, waiting, pendingBtn, pendingList, showWaiting, paintLoading, paint, checkPending };
}
