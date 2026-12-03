// Project scope (task 624): the one place that keeps an old project's answers out of a newer route, for every page.
// A page reads its data with fetch under /api/projects/<key>/. A read that started in an earlier route and answers after
// another project is shown never reaches its caller (its promise stays pending): the old page draws nothing, writes no
// address and starts no timer. Reads of the same project, reads started in the current route and writes pass untouched.
// When the project changes, the reads still in flight for the old project are cancelled too, so no connection is held.

export function projectOfUrl(url) {
  // The header switcher reads the counts of every project on purpose: those reads belong to no page.
  if (/^\/api\/projects\/[^/?#]+\/counts(?:[?#]|$)/.test(String(url))) return null;
  const m = /^\/api\/projects\/([^/?#]+)/.exec(String(url));
  return m ? decodeURIComponent(m[1]) : null;
}

/** Wraps `target.fetch`. Returns { key, enter(key) }: call enter(key) at the start of every route. */
export function installScopeGuard(target, generationOf) {
  const real = target.fetch.bind(target);
  const open = new Set();
  const guard = {
    key: null,
    enter(key) {
      guard.key = key;
      for (const read of [...open]) if (read.key !== key) read.controller.abort();
    },
  };
  target.fetch = (url, options) => {
    const key = projectOfUrl(url);
    const reading = !options || !options.method || String(options.method).toUpperCase() === 'GET';
    if (!key || !reading) return real(url, options);
    const started = generationOf();
    const controller = new AbortController();
    const outer = options?.signal;
    if (outer) { if (outer.aborted) controller.abort(); else outer.addEventListener('abort', () => controller.abort(), { once: true }); }
    const read = { key, controller };
    open.add(read);
    const stale = () => started !== generationOf() && key !== guard.key;
    const never = () => new Promise(() => {});
    return real(url, { ...options, signal: controller.signal }).then(
      r => { open.delete(read); return stale() ? never() : r; },
      e => { open.delete(read); return stale() ? never() : Promise.reject(e); });
  };
  return guard;
}
