import { get, post } from './api.js';

const sleep = ms => new Promise(r => setTimeout(r, ms));

/**
 * Triages the given tasks one after another through the server's triage job queue (it runs one triage at a time).
 * A 409 ("another task is being triaged", e.g. a pool run) is not an error for the person: the queue waits for
 * that job to end and asks again. A failed triage is counted and the queue goes on.
 * opts: base (api path of the project), ids, onProgress({ done, total, failed }), isStopped() checked between tasks,
 * pause(ms) for tests. Resolves to { done, total, failed, stopped }.
 */
export async function runTriageQueue({ base, ids, onProgress = () => {}, isStopped = () => false, pause = sleep }) {
  const total = ids.length;
  const out = { done: 0, total, failed: 0, stopped: false };
  onProgress({ ...out });
  for (const id of ids) {
    if (isStopped()) { out.stopped = true; break; }
    let job;
    for (;;) {
      try { job = await post(`${base}/tasks/${encodeURIComponent(id)}/triage`); break; }
      catch (e) {
        if (e.status !== 409) { job = null; break; }
        await pause(2000); // another triage holds the queue: wait for it, then ask again
        if (isStopped()) break;
      }
    }
    if (job) {
      while (job.isActive) { await pause(2000); job = (await get(`${base}/jobs/${encodeURIComponent(job.id)}`)).job; }
      if (job.status !== 'succeeded') out.failed++;
    } else if (!isStopped()) out.failed++;
    out.done++;
    onProgress({ ...out });
  }
  return out;
}
