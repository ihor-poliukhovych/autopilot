// The page notices a deploy (D-043): the server names the build of its page files in /api/state. A single-page app never
// loads its modules again on its own, so an open page compares the build it started with and reloads on the next page change.

/** True when both builds are known and differ. */
export const isNewBuild = (seen, now) => !!seen && !!now && seen !== now;

/**
 * Watches the build every `every` ms. `read` gives the current build id; `onNew` runs once when it changed.
 * Returns { started, changed(), stop() }.
 */
export function watchBuild(started, read, onNew, every = 60000) {
  let changed = false;
  const check = async () => {
    if (changed) return;
    try {
      const now = await read();
      if (isNewBuild(started, now)) { changed = true; onNew(now); }
    } catch { /* offline for a moment: try again later */ }
  };
  const timer = started ? setInterval(check, every) : null;
  if (timer && typeof timer.unref === 'function') timer.unref();
  return { started, check, changed: () => changed, stop: () => { if (timer) clearInterval(timer); } };
}
