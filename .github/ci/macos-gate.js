// The `macos-gate` job of release.yml (ADR 0294): may this run release without macOS? Writes `allowed=true` or
// `allowed=false` to GITHUB_OUTPUT. It says yes only when GitHub gave the macOS job no machine, or lost it, in this
// scheduled run of main and in the scheduled run of the day before. Anything it cannot tell is a no, an error included.
// Nothing here goes through a shell, and only fixed texts and ids are printed. REPORT_GH stands in for `gh` in tests.
"use strict";
const { execFileSync } = require("node:child_process");
const fs = require("node:fs");
const { neverGotRunner, lostRunner } = require("./job-result.js");

const env = process.env;
const MACOS = "test (macos-latest)";
const REQUIRED = ["test (windows-latest)", "test (ubuntu-latest)"];
// The annotation GitHub puts on the job. It tells a machine that was never given from a run that a person cancelled.
const NO_RUNNER = /^The job was not acquired by Runner of type hosted\b/;
const LOST_RUNNER = /^The hosted runner lost communication with the server\b/;

function ghApi(url) {
  const [file, first] = env.REPORT_GH ? [process.execPath, [env.REPORT_GH]] : ["gh", []];
  const answer = execFileSync(file, [...first, "api", url],
    { encoding: "utf8", maxBuffer: 64 * 1024 * 1024, stdio: ["ignore", "pipe", "inherit"] });
  return JSON.parse(answer);
}

/** The jobs of every attempt of a run. */
function jobsOf(run) {
  const { total_count: total, jobs } = ghApi(`repos/${env.GH_REPO}/actions/runs/${run}/jobs?filter=all&per_page=100`);
  if (jobs.length < total) throw new Error(`Run ${run} has more jobs than one page holds.`);
  return jobs;
}

function onlyFailure(job, expected) {
  const failures = ghApi(`repos/${env.GH_REPO}/check-runs/${job.id}/annotations?per_page=100`)
    .filter((annotation) => annotation.annotation_level === "failure");
  return failures.length > 0 && failures.every((annotation) => expected.test(annotation.message));
}

const noMachine = (job) =>
  (neverGotRunner(job) && onlyFailure(job, NO_RUNNER)) || (lostRunner(job) && onlyFailure(job, LOST_RUNNER));

/** Every attempt of the macOS job ended without a result because of the machine. */
function withoutMacMachine(jobs) {
  const mac = jobs.filter((job) => job.name === MACOS);
  return mac.length > 0 && mac.every(noMachine);
}

const failedStep = (job) => (job.steps ?? []).some((step) => step.conclusion === "failure");
const going = (job) => job.status === "queued" || job.status === "in_progress";

/**
 * What a run says about the code on macOS: "passed", "red", or null for no result. A job that ran on a machine and is
 * neither green nor lost counts as red (a failed test, a hang over the time limit, a cancel in the middle of the tests).
 * A job that is still going is red as soon as one of its steps failed.
 */
function macResult(jobs) {
  const all = jobs.filter((job) => job.name === MACOS);
  const mac = all.filter((job) => !going(job));
  const red = all.some((job) => going(job) && failedStep(job))
    || mac.some((job) => job.conclusion !== "success" && job.conclusion !== "skipped" && !neverRan(job) && !noMachine(job));
  if (red) return "red";
  return mac.some((job) => job.conclusion === "success") ? "passed" : null;
}

const neverRan = (job) => job.conclusion === "cancelled" && !job.runner_id && (job.steps ?? []).length === 0;

// The tags that start a release run. A fork or another branch can neither allow nor hide anything.
const VERSION_TAG = /^v\d+\.\d+\.\d+/;
const ofMainOrTag = (run) => run.head_repository?.full_name === env.GH_REPO
  && (run.head_branch === "main" || VERSION_TAG.test(run.head_branch));

const day = (run) => run.created_at.slice(0, 10);
const dayBefore = (date) => new Date(Date.parse(`${date}T00:00:00Z`) - 24 * 60 * 60 * 1000).toISOString().slice(0, 10);

/** Why this run may not release without macOS, or null when it may. */
function refusal() {
  if (env.GITHUB_REF !== "refs/heads/main") return "only main releases without macOS";
  const current = ghApi(`repos/${env.GH_REPO}/actions/runs/${env.RUN_ID}`);
  if (current.event !== "schedule" || current.head_branch !== "main") return "only a scheduled run of main does";

  // The jobs of the latest attempt of each name.
  const jobs = jobsOf(current.id);
  for (const name of REQUIRED) {
    const latest = jobs.filter((job) => job.name === name).sort((a, b) => b.run_attempt - a.run_attempt)[0];
    if (latest?.conclusion !== "success") return `${name} is not green`;
  }
  if (!withoutMacMachine(jobs)) return "macOS did not end for a missing or lost machine";

  // Newest first. A run keeps its creation time when it is run again, so a rerun is never a second day.
  // No branch filter: a run of a version tag has the tag as its branch.
  const runs = ghApi(`repos/${env.GH_REPO}/actions/workflows/release.yml/runs?per_page=100`).workflow_runs.filter(ofMainOrTag);
  const scheduled = runs.filter((run) => run.event === "schedule" && run.head_branch === "main");
  if (String(scheduled[0]?.id) !== String(current.id)) return "a newer scheduled run exists";
  const before = scheduled[1];
  if (!before || before.status !== "completed" || day(before) !== dayBefore(day(current))) {
    return "there is no finished scheduled run of the day before";
  }
  if (!withoutMacMachine(jobsOf(before.id))) return "the day before macOS did not end for a missing or lost machine";

  // Macos tests that really ran and failed stay in the way until a later run of main passes them. A pass of a tag does not
  // count: the tag may sit on an older commit. Without any pass in the list a red run could be further back, so it is a no.
  for (const run of runs) {
    const result = macResult(jobsOf(run.id));
    if (result === "red") return `the last macOS result is not green (run ${Number(run.id)})`;
    if (result === "passed" && run.head_branch === "main") return null;
  }
  return "the last runs hold no macOS pass on main";
}

let why;
try {
  why = refusal();
} catch (error) {
  console.log(`::warning::The gate could not read what it needs: ${error.message.split("\n")[0]}`);
  why = "it cannot tell";
}
console.log(why === null
  ? "GitHub gave macOS no machine, or lost it, on two days in a row: this run releases without macOS."
  : `No release without macOS: ${why}.`);
fs.appendFileSync(env.GITHUB_OUTPUT, `allowed=${why === null}\n`);
