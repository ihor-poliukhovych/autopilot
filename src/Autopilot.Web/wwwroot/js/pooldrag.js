// Drag and drop for the Pool queue (#648). The whole row is the grab area; the pointer moves the row, a blue line
// shows where it lands, and the drop calls `onDrop(id, toIndex)`. The maths is pure so the tests can run it without a DOM.

/** The slot (0 to rows.length, "before row n") a pointer at `y` points to, from the vertical middles of the rows. */
export function slotAt(mids, y) {
  let n = 0;
  for (const mid of mids) if (y > mid) n++;
  return n;
}

/** The index the row takes when it is dropped into `slot`; null when it would stay where it is. */
export function targetIndex(from, slot) {
  const to = slot > from ? slot - 1 : slot;
  return to === from ? null : to;
}

/** Where a keyboard move goes: Alt+Up, Alt+Down or Alt+Home from index `from` of `count` rows. Null when nothing moves. */
export function keyTarget(key, from, count) {
  const to = key === 'ArrowUp' ? from - 1 : key === 'ArrowDown' ? from + 1 : key === 'Home' ? 0 : null;
  return to === null || to < 0 || to >= count || to === from ? null : to;
}

const MOVE_PX = 4;

/**
 * Makes the rows of `list` draggable. `onDrop(id, toIndex)` gets the row's id and the index (among the rows now
 * in the list) it was dropped on. Touch grabs only the handle, so a finger can still scroll the page.
 * Returns a function that stops everything.
 */
export function attachDrag(list, { rowSel = '.pool-q', handleSel = '.pool-q-handle', onDrop, rectOf = el => el.getBoundingClientRect() }) {
  let drag = null;
  let swallowClick = false;

  const rows = () => [...list.querySelectorAll(rowSel)];
  const clearMarks = () => { for (const r of rows()) { r.classList.toggle('drop-before', false); r.classList.toggle('drop-after', false); } };

  const finish = () => {
    if (!drag) return;
    drag.row.classList.toggle('drag', false);
    drag.row.style.transform = '';
    if (drag.pos) drag.pos.textContent = drag.posText;
    clearMarks();
    drag = null;
  };

  list.addEventListener('pointerdown', e => {
    if (drag || (e.button ?? 0) > 0) return;
    if (e.target.closest('a, button, input, select, textarea')) return;
    const row = e.target.closest(rowSel);
    if (!row || row.getAttribute('data-drag') === 'off') return;
    if (e.pointerType === 'touch' && !e.target.closest(handleSel)) return;
    drag = { id: row.getAttribute('data-id'), row, startY: e.clientY, pointer: e.pointerId, active: false, slot: null, pos: row.querySelector('.p'), posText: row.querySelector('.p')?.textContent ?? '' };
    try { list.setPointerCapture?.(e.pointerId); } catch { /* a pointer that is gone: the drag simply goes on without capture */ }
  });

  list.addEventListener('pointermove', e => {
    if (!drag || e.pointerId !== drag.pointer) return;
    const dy = e.clientY - drag.startY;
    if (!drag.active) {
      if (Math.abs(dy) < MOVE_PX) return;
      drag.active = true;
      const all = rows();
      drag.all = all;
      drag.from = all.indexOf(drag.row);
      drag.mids = all.map(r => { const b = rectOf(r); return b.top + b.height / 2; });
      drag.row.classList.toggle('drag', true);
    }
    drag.row.style.transform = `translateY(${dy}px)`;
    drag.slot = slotAt(drag.mids, drag.mids[drag.from] + dy);
    const to = targetIndex(drag.from, drag.slot);
    clearMarks();
    if (to !== null) {
      if (drag.slot < drag.all.length) drag.all[drag.slot].classList.toggle('drop-before', true);
      else drag.all[drag.all.length - 1].classList.toggle('drop-after', true);
      if (drag.pos) drag.pos.textContent = `→${to + 1}`;
    } else if (drag.pos) drag.pos.textContent = drag.posText;
    e.preventDefault?.();
  });

  const up = e => {
    if (!drag || e.pointerId !== drag.pointer) return;
    const done = drag;
    const dropped = done.active && e.type === 'pointerup' ? targetIndex(done.from, done.slot) : null;
    if (done.active) { swallowClick = true; setTimeout(() => { swallowClick = false; }, 0); }
    try { list.releasePointerCapture?.(e.pointerId); } catch { /* already released */ }
    finish();
    if (dropped !== null) onDrop(done.id, dropped);
  };
  list.addEventListener('pointerup', up);
  list.addEventListener('pointercancel', up);
  // A drag that ends over a link must not follow it.
  list.addEventListener('click', e => { if (swallowClick) { swallowClick = false; e.preventDefault(); e.stopPropagation(); } }, true);
  list.addEventListener('keydown', e => { if (drag?.active && e.key === 'Escape') { e.preventDefault?.(); finish(); } });
  return finish;
}
