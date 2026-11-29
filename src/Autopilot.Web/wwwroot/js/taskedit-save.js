/**
 * Save of an existing task on the edit page: the request body and a small flow with busy and error state.
 * No network and no DOM: `send(body)` does the request (see taskActions(...).save).
 */

/**
 * Body of PUT /api/projects/{key}/tasks/{number}: title, text (as `body`), labels, paths, parent, state and the
 * loaded version. In tracker projects (`readOnly`) title, text and labels are edited in the tracker, so they are
 * left out and the server keeps them. Paths and parent are sent when the page knows them; parent null clears it (0).
 */
export function saveBody(values = {}, { readOnly = false, version = null } = {}) {
  const body = {};
  if (!readOnly) {
    body.title = String(values.title ?? '');
    body.body = String(values.text ?? '');
    body.labels = Array.isArray(values.labels) ? [...values.labels] : [];
  }
  if (values.paths !== undefined) body.paths = Array.isArray(values.paths) ? [...values.paths] : [];
  if (values.parent !== undefined) body.parent = values.parent === null || values.parent === '' ? 0 : Number(values.parent);
  body.state = values.state === 'closed' ? 'closed' : 'open';
  if (version !== null && version !== undefined) body.version = version;
  return body;
}

/** The reason a save failed, as the server said it (for a 409: 'The task changed since you loaded it: version 7 vs yours 6.'). */
export function failureReason(error) {
  if (!error) return '';
  const text = error.message || String(error);
  return text || 'The task was not saved.';
}

/**
 * Save flow for one task. `run()` sends one request at a time: a call while a save is running sends nothing and
 * returns false. On success the store is marked saved, the error clears and the version from the response is used
 * next time. On failure the edits stay in the store and `error()` holds the reason.
 * `getState()` gives the task state (open / closed) sent with the save.
 */
export function createSaveFlow({ store, send, version = null, readOnly = false, getState = () => 'open' } = {}) {
  let busy = false;
  let error = null;
  let current = version ?? null;
  const listeners = new Set();
  const emit = () => { for (const f of [...listeners]) f(); };
  const values = () => ({
    title: store.get('title'), text: store.get('text'), labels: store.get('labels'),
    paths: store.get('paths'), parent: store.get('parent'), state: getState(),
  });
  return {
    isBusy: () => busy,
    error: () => error,
    version: () => current,
    setVersion(v) { current = v ?? null; },
    body: () => saveBody(values(), { readOnly, version: current }),
    async run() {
      if (busy || !send) return false;
      busy = true;
      emit();
      let result;
      try {
        result = await send(saveBody(values(), { readOnly, version: current }));
      } catch (e) {
        busy = false;
        error = failureReason(e);
        emit();
        return false;
      }
      if (result && Number.isInteger(result.version)) current = result.version;
      busy = false;
      error = null;
      store.markSaved();
      emit();
      return true;
    },
    subscribe(fn) { listeners.add(fn); return () => listeners.delete(fn); },
  };
}
