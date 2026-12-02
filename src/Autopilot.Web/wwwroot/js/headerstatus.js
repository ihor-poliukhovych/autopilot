// Task 662: the pool state in the header status box (dot and word). The live time and the refresh icon of the page sit
// in the same box (dom.js mountLive). Tones: run (green), idle (grey), paused (amber), failed (red).

/** What the box shows. `failed`: the state could not be read; `paused`: a pool waits on the account; `running`: how many runs are active (a project: 0 or 1). */
export function statusView({ busy = false, paused = false, failed = false, running = busy ? 1 : 0, overall = false } = {}) {
  if (failed) return { text: 'No data', tone: 'failed', title: 'The pool state could not be read' };
  if (paused) return { text: 'Paused', tone: 'paused', title: 'The pool is paused: open the Pool page' };
  if (running > 0) return { text: overall && running > 1 ? `${running} runs active` : overall ? '1 run active' : 'Run active', tone: 'run', title: overall ? 'Runs are active: open Projects' : 'A run is active: open the Pool page' };
  return { text: 'Idle', tone: 'idle', title: overall ? 'Nothing runs now: open Projects' : 'Nothing runs now: open the Pool page' };
}

/** The Pool page of a project: the word of the status box points here (without a project: Projects). */
export const poolHref = key => (key ? `#/p/${encodeURIComponent(key)}/pool` : '#/projects');

const EVERY_MS = 10000;

/**
 * The status box on every page (task 662). The chip (dot and word) shows the open project's pool state, or the overall state
 * without a project. ONE timer reads it every 10 s while the tab is visible. A page with its own live indicator keeps it
 * (dom.js mountLive); on every other page ensureLive() mounts the header's own indicator (time and refresh icon) in the same box.
 * `readRuns(key)` gives { status: { busy } }, `readPauses()` the list of { key, pause }, `readState()` { projects }, `readCounts(key)` { running }.
 */
export function headerStatus({ chip, readRuns, readPauses, readState, readCounts, liveIndicator, mountLive, hasLive }) {
  let timer = null;
  let key = null;
  let gen = 0;
  let own = null;
  const draw = (view) => {
    chip.hidden = false;
    chip.href = poolHref(key);
    chip.dataset.tone = view.tone;
    chip.title = view.title;
    chip.replaceChildren(Object.assign(document.createElement('span'), { className: 'hdr-dot' }), Object.assign(document.createElement('span'), { className: 'hdr-word', textContent: view.text }));
  };
  const compute = async () => {
    const pauses = await readPauses().catch(() => []);
    if (key) {
      const runs = await readRuns(key);
      return statusView({ busy: runs?.status?.busy === true, paused: (pauses ?? []).some(p => p.key === key && p.pause) });
    }
    const state = await readState();
    const counts = await Promise.all((state?.projects ?? []).map(p => readCounts(p.key).catch(() => null)));
    return statusView({ overall: true, running: counts.reduce((n, c) => n + (c?.running ?? 0), 0), paused: (pauses ?? []).length > 0 });
  };
  /** Reads once; true when it worked. The header's own live indicator beats with the result. */
  const read = async () => {
    const mine = gen;
    let view; let ok = true;
    try { view = await compute(); } catch { view = statusView({ failed: true }); ok = false; }
    if (mine !== gen) return ok;
    draw(view);
    if (own && own.isConnected !== false && hasLive() && own.beat) own.beat(ok);
    return ok;
  };
  const stop = () => { gen++; if (timer) clearInterval(timer); timer = null; };
  return {
    read,
    /** Starts the one timer for the open project (null: no project). */
    show(next) {
      stop();
      key = next;
      read();
      timer = setInterval(() => (document.hidden ? undefined : read()), EVERY_MS);
      if (timer && typeof timer.unref === 'function') timer.unref();
    },
    /** After a page is drawn: when it mounted no live indicator, the header mounts its own (no second timer). */
    ensureLive() {
      if (hasLive()) { own = null; return; }
      own = liveIndicator({ every: EVERY_MS / 1000, onRefresh: async () => { if (!(await read())) throw new Error('The pool state could not be read.'); } });
      mountLive(own);
      own.beat(chip.dataset.tone !== 'failed');
    },
    stop,
  };
}
