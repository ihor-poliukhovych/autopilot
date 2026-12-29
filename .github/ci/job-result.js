// How GitHub shows a job whose machine was missing or lost (ADR 0294). Used by report-release.js and macos-gate.js.
// Both answer "no" when in doubt, so the job then counts as failed or cancelled tests, as before.
"use strict";

/** The job never got a machine: no runner and no step. A person who cancels a queued job leaves the same shape. */
const neverGotRunner = (job) => job.conclusion === "cancelled" && job.runner_id === 0 && (job.steps ?? []).length === 0;

/** The job lost its machine during the tests: it failed, no step failed, and the Test step has no conclusion. */
function lostRunner(job) {
  const steps = job.steps ?? [];
  return job.conclusion === "failure"
    && !steps.some((step) => step.conclusion === "failure")
    && steps.some((step) => step.name === "Test" && step.conclusion === null);
}

module.exports = { neverGotRunner, lostRunner };
