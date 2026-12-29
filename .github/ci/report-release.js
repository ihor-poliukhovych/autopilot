// The `report` job of release.yml (ADR 0266). It reads the jobs of this run and opens, updates or closes one issue per
// kind of result. A run that ended with a published version, or with nothing new to publish, opens nothing.
// Titles, job names, step names and test names reach GitHub as arguments or files, never through a shell.
// REPORT_GH names a Node script that stands in for `gh` (the tests set it).
"use strict";
const { execFileSync } = require("node:child_process");
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const { neverGotRunner, lostRunner } = require("./job-result.js");

const env = process.env;
const RELEASE_JOB = "Pack, push and release";
const MACOS_JOB = "test (macos-latest)";
const TEST_JOB = /^test \(((windows|ubuntu|macos)-latest)\)$/;

const KINDS = {
  testsFailed: {
    label: "tests-red",
    color: "b60205",
    description: "The nightly test run of main is red",
    title: "Nightly tests are red on main",
  },
  stopped: {
    label: "release-cancelled",
    color: "fbca04",
    description: "A job of the daily release was cancelled or timed out",
    title: "A daily release job was cancelled or timed out",
  },
  publishFailed: {
    label: "publish-failed",
    color: "5319e7",
    description: "The daily release passed the tests and failed to publish",
    title: "The daily release failed to publish",
  },
};

function gh(...args) {
  const [file, first] = env.REPORT_GH ? [process.execPath, [env.REPORT_GH]] : ["gh", []];
  return execFileSync(file, [...first, ...args], { encoding: "utf8", maxBuffer: 64 * 1024 * 1024, stdio: ["ignore", "pipe", "inherit"] });
}

const ghJson = (...args) => JSON.parse(gh(...args));

/** What this run ended with: the jobs of each kind of result, and which open issues a good result closes. */
function outcome(jobs) {
  const tests = jobs.filter((job) => TEST_JOB.test(job.name));
  const release = jobs.find((job) => job.name === RELEASE_JOB);
  // A lost machine is a failure for GitHub and no failed test (ADR 0294).
  const testsFailed = tests.filter((job) => job.conclusion === "failure" && !lostRunner(job));
  // Cancelled (which is also how GitHub ends a job over its time limit), timed out, never run, or its machine lost.
  const stopped = tests.filter((job) => job.conclusion !== "success" && !testsFailed.includes(job));
  if (tests.length < 3 && testsFailed.length === 0 && stopped.length === 0) {
    stopped.push({ name: "test", conclusion: "did not run" });
  }

  const testsPassed = tests.length === 3 && tests.every((job) => job.conclusion === "success");
  const released = testsPassed && release?.conclusion === "success";
  const publishFailed = release?.conclusion === "failure" ? [release] : [];
  // After a red or cancelled test job the release job is skipped, and the test job already says why.
  if (testsPassed && !released && publishFailed.length === 0) {
    stopped.push(release ?? { name: RELEASE_JOB, conclusion: "did not run" });
  }

  const onMain = env.GITHUB_REF === "refs/heads/main";
  return {
    report: { testsFailed, stopped, publishFailed },
    close: {
      testsFailed: onMain && testsPassed,
      stopped: onMain && released,
      // Only a version that really went out: a failed tag run leaves a tag, and main then has "nothing new".
      publishFailed: released && env.PUBLISH === "true",
    },
  };
}

function failingTests(job) {
  const system = TEST_JOB.exec(job.name)[1];
  const root = path.join(env.RESULTS_DIR || "results", `test-results-${system}`);
  if (!fs.existsSync(root)) return "";
  const names = new Set();
  for (const file of fs.readdirSync(root, { recursive: true }).filter((f) => f.endsWith(".trx"))) {
    for (const [result] of fs.readFileSync(path.join(root, file), "utf8").matchAll(/<UnitTestResult\b[^>]*>/g)) {
      const name = /outcome="Failed"/.test(result) && /testName="([^"]*)"/.exec(result);
      if (name) names.add(name[1].replace(/&quot;/g, '"').replace(/&lt;/g, "<").replace(/&gt;/g, ">").replace(/&amp;/g, "&"));
    }
  }
  if (names.size === 0) return "";
  // A code block: a name with `@` or `#` in it must not notify anybody or link an issue.
  const list = [...names].sort().slice(0, 50).map((name) => `- ${name}`).join("\n");
  return `Failing tests on ${system} (up to 50):\n\n\`\`\`text\n${list}\n\`\`\``;
}

function ending(job) {
  if (lostRunner(job)) return `${job.conclusion}, the runner was lost before the tests finished`;
  // A queued job that a person cancelled looks the same as one that GitHub gave no machine.
  return neverGotRunner(job) ? `${job.conclusion} before it ran on a runner` : job.conclusion;
}

/** `otherFailure`: a test or the publish failed in this run, so nothing is started again. */
function bodyOf(kind, jobs, otherFailure) {
  const run = `Run: ${env.RUN_URL}\nCommit: ${env.GITHUB_SHA}\nRef: ${env.GITHUB_REF}`;
  const list = (title, items) => `${title}\n${items.map((item) => `- ${item}`).join("\n")}`;
  if (kind === "testsFailed") {
    const names = jobs.map(failingTests).filter(Boolean);
    return [
      "The full test run failed, so nothing was published.",
      run,
      list("Failed jobs:", jobs.map((job) => job.name)),
      ...(names.length ? names : ["No failing test names could be read from the test results; see the run for the log."]),
    ].join("\n\n");
  }
  if (kind === "stopped") {
    const inRelease = jobs.some((job) => job.name === RELEASE_JOB && !["skipped", "did not run"].includes(job.conclusion));
    // Only the first attempt of a scheduled run of main can publish without macOS.
    const macMachine = env.GITHUB_REF === "refs/heads/main" && env.GITHUB_EVENT_NAME === "schedule"
      && env.GITHUB_RUN_ATTEMPT === "1"
      && jobs.every((job) => job.name === MACOS_JOB && (neverGotRunner(job) || lostRunner(job)));
    const published = macMachine
      ? "If GitHub gave the job no machine, or lost it, in the scheduled runs of two days in a row, and Windows and Ubuntu "
        + "are green, the job `Pack, push and release without macOS` of this run publishes a version marked "
        + "\"not tested on macOS\" "
        + "(ADR 0294): check the run and the GitHub releases."
      : "Nothing was published.";
    return [
      "A job of the release run did not finish: cancelled, over its time limit, without a runner or its runner lost. This is not a test failure.",
      inRelease
        ? "The publish job did not finish, so check NuGet.org and the GitHub releases: the version may be partly published."
        : published,
      ...restartNote(jobs, otherFailure),
      run,
      list("Jobs:", jobs.map((job) => `${job.name}: ${ending(job)}`)),
    ].join("\n\n");
  }
  const steps = jobs.flatMap((job) => job.steps ?? []).filter((step) => step.conclusion === "failure");
  return [
    "The tests passed and the publish job failed. This is not a test failure.",
    "The release is not complete: check whether the version reached NuGet.org and the GitHub releases.",
    run,
    steps.length ? list("Failed steps:", steps.map((step) => step.name)) : "See the run for the failed step.",
  ].join("\n\n");
}

/** How many attempts of this run the workflow "Restart macOS" started (ADR 0318); a rerun by a person is not one. */
function restartsTried() {
  let tried = 0;
  for (let attempt = 2; attempt <= Number(env.GITHUB_RUN_ATTEMPT); attempt++) {
    const run = ghJson("api", `repos/${env.GH_REPO}/actions/runs/${env.RUN_ID}/attempts/${attempt}`);
    if (run.triggering_actor?.login === "github-actions[bot]") tried++;
  }
  return tried;
}

/** Only a scheduled run of main is restarted. A count that cannot be read must not stop the report. */
function restartNote(jobs, otherFailure) {
  if (env.GITHUB_REF !== "refs/heads/main" || env.GITHUB_EVENT_NAME !== "schedule") return [];
  let tried;
  try {
    tried = String(restartsTried());
  } catch (error) {
    console.log(`::warning::Could not count the restarts: ${error.message.split("\n")[0]}`);
    tried = "unknown";
  }
  const mayFollow = !otherFailure && Number(env.GITHUB_RUN_ATTEMPT) <= 2
    && jobs.every((job) => job.name === MACOS_JOB && (neverGotRunner(job) || lostRunner(job)));
  return [`Automatic restarts of the macOS job tried in this run: ${tried} (at most 2).`
    + (mayFollow
      ? " The workflow `Restart macOS` may start it again when this run is over. A later attempt that releases closes this issue."
      : "")];
}

/** The open issues with this marker label, the newest first. */
const openIssues = (kind) =>
  ghJson("issue", "list", "--label", KINDS[kind].label, "--state", "open", "--limit", "20", "--json", "number")
    .map((issue) => issue.number)
    .sort((a, b) => b - a);

/**
 * The number of a pull request that was meant to fix the issue and did not: it is of this repository, it references the
 * issue, it was merged after the issue was opened, and the tested commit holds its merge commit. Otherwise null.
 */
function triedFix(number) {
  const [owner, name] = env.GH_REPO.split("/");
  const pull = "... on PullRequest { number mergedAt mergeCommit { oid } repository { nameWithOwner } }";
  const query = `query($owner: String!, $name: String!, $number: Int!) {
    repository(owner: $owner, name: $name) { issue(number: $number) { createdAt
      timelineItems(last: 100, itemTypes: [CROSS_REFERENCED_EVENT, CONNECTED_EVENT]) { nodes {
        ... on CrossReferencedEvent { source { ${pull} } }
        ... on ConnectedEvent { subject { ${pull} } } } } } } }`;
  const { issue } = ghJson("api", "graphql", "-f", `query=${query}`, "-f", `owner=${owner}`, "-f", `name=${name}`,
    "-F", `number=${number}`).data.repository;
  const fix = issue.timelineItems.nodes
    .map((node) => node.source ?? node.subject)
    .find((pr) => pr?.mergedAt && pr.mergeCommit
      && pr.repository.nameWithOwner === env.GH_REPO
      && Date.parse(pr.mergedAt) > Date.parse(issue.createdAt)
      // "ahead" or "identical": the tested commit holds the merge commit. A fix merged during the run is not tested yet.
      // Only the status: the whole answer carries every patch between the two commits.
      && ["ahead", "identical"].includes(
        gh("api", `repos/${env.GH_REPO}/compare/${pr.mergeCommit.oid}...${env.GITHUB_SHA}?per_page=1`, "--jq", ".status").trim()));
  return fix ? fix.number : null;
}

function createIssue(kind, body) {
  const { label, color, description, title } = KINDS[kind];
  for (const [name, hex, text] of [["bug", "d73a4a", "Something is broken"], [label, color, description],
    ["urgent", "d93f0b", "Do this before other work"]]) {
    try {
      gh("label", "create", name, "--color", hex, "--description", text);
    } catch {
      // The label exists already.
    }
  }
  const url = gh("issue", "create", "--title", title, "--label", "bug", "--label", label, "--label", "urgent",
    "--body-file", bodyFile(body)).trim();
  return url.slice(url.lastIndexOf("/") + 1);
}

function bodyFile(body) {
  const file = path.join(fs.mkdtempSync(path.join(os.tmpdir(), "release-report-")), "body.md");
  fs.writeFileSync(file, body + "\n");
  return file;
}

function report(kind, jobs, otherFailure) {
  const body = bodyOf(kind, jobs, otherFailure);
  const open = openIssues(kind);
  if (open.length === 0) {
    console.log(`Opened #${createIssue(kind, body)} (${kind}).`);
    return;
  }

  const [newest] = open;
  let fix = null;
  try {
    fix = triedFix(newest);
  } catch (error) {
    // A comment loses nothing; a wrong close would.
    console.log(`::warning::Could not look for a merged fix of #${newest}: ${error.message}`);
  }

  if (fix === null) {
    gh("issue", "edit", String(newest), "--add-label", "bug", "--add-label", "urgent");
    gh("issue", "comment", String(newest), "--body-file", bodyFile(body));
    console.log(`Commented on #${newest} (${kind}).`);
    return;
  }

  // The new issue first: if this fails, the old one stays open.
  const why = `#${fix} was merged for #${newest}, and a commit that holds it has the same result.`;
  const created = createIssue(kind, `${body}\n\nReplaces #${newest}: ${why}`);
  for (const number of open) {
    gh("issue", "close", String(number), "--reason", "not planned", "--comment", `Replaced by #${created}: ${why}`);
  }
  console.log(`Replaced #${newest} by #${created} (${kind}).`);
}

function close(kind) {
  for (const number of openIssues(kind)) {
    gh("issue", "close", String(number), "--reason", "completed",
      "--comment", `A later run passed this point, so this is closed. Run: ${env.RUN_URL} (commit ${env.GITHUB_SHA})`);
    console.log(`Closed #${number} (${kind}).`);
  }
}

function main() {
  // A run by hand from another branch only tests.
  if (env.GITHUB_REF !== "refs/heads/main" && !env.GITHUB_REF.startsWith("refs/tags/v")) {
    console.log(`Nothing is reported for ${env.GITHUB_REF}.`);
    return;
  }

  const { jobs } = ghJson("api", `repos/${env.GH_REPO}/actions/runs/${env.RUN_ID}/jobs?per_page=100`);
  const result = outcome(jobs);
  const otherFailure = result.report.testsFailed.length > 0 || result.report.publishFailed.length > 0;
  for (const kind of Object.keys(KINDS)) {
    // One kind that fails must not silence the others; the job still ends red.
    try {
      if (result.report[kind].length > 0) report(kind, result.report[kind], otherFailure);
      else if (result.close[kind]) close(kind);
    } catch (error) {
      console.log(`::error::${kind}: ${error.message}`);
      process.exitCode = 1;
    }
  }
}

main();
