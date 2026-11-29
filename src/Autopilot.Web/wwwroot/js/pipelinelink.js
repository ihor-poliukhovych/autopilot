// Where the "Run active" pill points: Pipeline filtered to running while a run is active, plain Pipeline when idle.
export const pipelineHref = (key, busy) => `#/p/${encodeURIComponent(key)}/pipeline${busy ? '/running' : ''}`;

/** Old Runs list addresses (#/p/<key>/runs or /run, no id) move to Pipeline; run detail links keep their page. */
export const isOldRunsList = (tab, rest) => (tab === 'runs' || tab === 'run') && !(rest && rest.length);
