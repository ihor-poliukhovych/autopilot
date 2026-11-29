/**
 * Leave guard of the task edit page. While the store is dirty:
 *  - a beforeunload handler calls preventDefault;
 *  - a hash route change asks `confirm()`; if declined, the previous hash is restored.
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
  const onHash = () => {
    const next = win.location.hash;
    if (restoring) { restoring = false; return; }
    if (!store.isDirty() || confirm(message)) { lastHash = next; return; }
    restoring = true;
    win.location.hash = lastHash;
  };
  win.addEventListener('beforeunload', onUnload);
  win.addEventListener('hashchange', onHash);
  return () => {
    win.removeEventListener('beforeunload', onUnload);
    win.removeEventListener('hashchange', onHash);
  };
}
