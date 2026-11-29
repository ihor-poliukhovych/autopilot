/**
 * Change store of the task edit page. Tracks named fields with a saved and a current value.
 * fields: { name: { label?, value } }. No network, no DOM.
 */
export function createChangeStore(fields = {}) {
  const saved = new Map();
  const current = new Map();
  const labels = new Map();
  const listeners = new Set();
  for (const [name, def] of Object.entries(fields)) {
    saved.set(name, def?.value);
    current.set(name, def?.value);
    labels.set(name, def?.label || name);
  }
  const same = (a, b) => a === b || JSON.stringify(a) === JSON.stringify(b);
  const emit = () => { for (const f of [...listeners]) f(); };
  const names = () => [...current.keys()].filter(n => !same(current.get(n), saved.get(n)));
  return {
    get: name => current.get(name),
    getSaved: name => saved.get(name),
    set(name, value) {
      if (!current.has(name)) { saved.set(name, undefined); labels.set(name, name); }
      current.set(name, value);
      emit();
    },
    changed: names,
    changedLabels: () => names().map(n => labels.get(n)),
    isDirty: () => names().length > 0,
    markSaved() { for (const [n, v] of current) saved.set(n, v); emit(); },
    discard() { for (const [n, v] of saved) current.set(n, v); emit(); },
    subscribe(fn) { listeners.add(fn); return () => listeners.delete(fn); },
  };
}
