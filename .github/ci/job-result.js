// How GitHub shows a job whose machine was missing or lost (ADR 0294). Used by report-release.js, macos-gate.js and
// restart-macos.js. All answer "no" when in doubt, so the job then counts as failed or cancelled tests, as before.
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

// The annotation GitHub puts on the job. It tells a machine that was never given from a run that a person cancelled.
const NO_RUNNER = /^The job was not acquired by Runner of type hosted\b/;
const LOST_RUNNER = /^The hosted runner lost communication with the server\b/;

/** The shape of the job and its only failure annotations both say that the machine was missing or lost. */
function noMachine(job, annotationsOf) {
  const expected = neverGotRunner(job) ? NO_RUNNER : lostRunner(job) ? LOST_RUNNER : null;
  if (expected === null) return false;
  const failures = annotationsOf(job).filter((annotation) => annotation.annotation_level === "failure");
  return failures.length > 0 && failures.every((annotation) => expected.test(annotation.message));
}

module.exports = { neverGotRunner, lostRunner, noMachine };
