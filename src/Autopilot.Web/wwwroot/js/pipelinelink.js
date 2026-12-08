// Where the "Run active" pill points: Pipeline filtered to running while a run is active, plain Pipeline when idle.
export const pipelineHref = (key, busy) => `#/p/${encodeURIComponent(key)}/pipeline${busy ? '/running' : ''}`;

/** Pipeline with one task selected in the detail panel. */
export const pipelineTaskHref = (key, id) => `#/p/${encodeURIComponent(key)}/pipeline/${encodeURIComponent(id)}`;

/** Pipeline with one task selected and its jobs and live log in view (#858). */
export const pipelineLogHref = (key, id) => `${pipelineTaskHref(key, id)}/log`;

/** An old Runs address (#/p/<key>/runs, /runs/<id>, /run/<id>): the Runs pages are gone (D-056). */
export const isOldRuns = tab => tab === 'runs' || tab === 'run';

/**
 * Where an old Runs address goes: the run's task in the Pipeline panel, or the Pipeline list when there is no run id
 * or the run cannot be read. `fetchRun(id)` returns the run detail ({ run: { workItemId } }).
 */
export async function runRedirect(key, rest, fetchRun) {
  const list = `#/p/${encodeURIComponent(key)}/pipeline`;
  const id = rest && rest[0];
  if (!id) return list;
  try {
    const detail = await fetchRun(id);
    const task = detail && detail.run && detail.run.workItemId;
    return task !== undefined && task !== null && task !== '' ? pipelineTaskHref(key, task) : list;
  } catch { return list; }
}
