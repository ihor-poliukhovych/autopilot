/**
 * Leave guard of a page with unsaved changes (the task edit page, the add-project wizard). While the store is dirty:
 *  - a beforeunload handler calls preventDefault;
 *  - a hash route change asks `confirm()`; if declined, the previous hash is restored.
 * The hashchange handler runs in the capture phase, before the app router, and stops the event when the person
 * stays, so the router does not leave the page (and does not draw it again when the old hash comes back).
 * Returns a cleanup function that removes both handlers.
 */
export function leaveGuard(store, { win = globalThis.window, confirm = msg => win.confirm(msg), message = 'You have unsaved changes. Leave this page?' } = {}) {
  let lastHash = win.location?.hash ?? '';
  let restoring = false;
  const onUnload = ev => {
    if (!store.isDirty()) return;
    ev.preventDefault();
    ev.returnValue = '';
  };
  const onHash = ev => {
    const next = win.location.hash;
    if (restoring) { restoring = false; ev?.stopImmediatePropagation?.(); return; }
    if (!store.isDirty() || confirm(message)) { lastHash = next; return; }
    ev?.stopImmediatePropagation?.();
    restoring = true;
    win.location.hash = lastHash;
  };
  win.addEventListener('beforeunload', onUnload);
  win.addEventListener('hashchange', onHash, true);
  return () => {
    win.removeEventListener('beforeunload', onUnload);
    win.removeEventListener('hashchange', onHash, true);
  };
}
