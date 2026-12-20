# Architecture decision records

This folder holds the architecture decision records (ADRs) of Autopilot. An ADR records one
decision: why we made it, what we chose, and what it costs.

## Format

- Each ADR is one file named `NNNN-short-title.md`, where `NNNN` is a four-digit number
  (for example `0001-local-task-store.md`).
- Numbers are unique and never reused. A new ADR takes the next free number. When a pool task's record meets
  another record with the same number in a merge, the pool gives the task's record the next free number itself
  (ADR 0053); nobody renumbers it by hand.
- The first line is `# NNNN. Title`, and its number must equal the file name prefix.
- Copy [template.md](template.md) to start a new ADR. Every ADR has these sections:
  Status, Date, Context, Decision, Consequences, Alternatives considered.
- Status is one of `proposed`, `accepted` or `superseded by NNNN`.

## Rules

- An ADR is never edited after it is accepted, except for its status.
- To change a decision, write a new ADR that supersedes the old one. Then set the
  old ADR's status to `superseded by NNNN`, where NNNN is the new ADR's number.
- The list of records is not kept by hand. It comes from the files in this folder: list the folder, or open the
  Decisions page of the UI, which reads the title, status and date of each file. Do not add a row for a new ADR
  anywhere in this file (ADR 0234).

The test `AdrStructureTests` in `tests/Autopilot.Core.Tests/Docs` checks these rules.

Numbers of records converted from `DECISIONS.md`: D-001 to D-011 are 0001 to 0011, and D-012 to D-025
are 0015 to 0028, because 0012 to 0014 were taken by new records. Each converted record names its D number
in its Context.
## Index

| Number | Title | Status | Date |
|--------|-------|--------|------|
| [0001](0001-a-tool-not-a-demo.md) | A tool, not a demo | accepted | Not recorded |
| [0002](0002-written-from-scratch.md) | Written from scratch | accepted | Not recorded |
| [0003](0003-agent-runs-through-claude-code-on-a-subscription.md) | Agent runs through Claude Code on a subscription | superseded by 0195 | Not recorded |
| [0004](0004-local-tasks-by-default-integrations-as-modules.md) | Local tasks by default, integrations as modules | accepted | Not recorded |
| [0005](0005-project-settings-live-in-the-project.md) | Project settings live in the project, out of the agent's reach | accepted | Not recorded |
| [0006](0006-secrets.md) | Secrets | accepted | Not recorded |
| [0007](0007-model-per-role.md) | Model per role | accepted | Not recorded |
| [0008](0008-licence.md) | Licence | proposed | Not recorded |
| [0009](0009-visibility.md) | Visibility | accepted | Not recorded |
| [0010](0010-publishing-is-allowed.md) | Publishing is allowed | accepted | 2026-11-26 |
| [0011](0011-name-dev-autopilot.md) | Name: Dev Autopilot | accepted | 2026-11-26 |
| [0012](0012-issue-loop-trust-rules.md) | Issue loop trust rules | proposed | 2026-11-30 |
| [0013](0013-event-log-per-task.md) | Event log per task | accepted | 2026-12-02 |
| [0014](0014-second-opinion-reviewer.md) | Second-opinion reviewer on a different model | accepted | 2026-12-02 |
| [0015](0015-project-data-lives-in-a-per-user-workspace.md) | Project data lives in a per-user workspace | accepted | 2026-11-26 |
| [0016](0016-pool-jobs-runs-and-schedule-live-in-the-workspace-database.md) | Pool, jobs, runs and schedule live in the workspace database | accepted | 2026-11-26 |
| [0017](0017-local-tasks-are-the-hub-trackers-sync-to-them.md) | Local tasks are the hub; trackers sync to them | accepted | 2026-11-26 |
| [0018](0018-azure-devops-write-back-is-idempotent-draft-only-and-checked.md) | Azure DevOps write-back is idempotent, draft-only and checked in words | accepted | 2026-11-26 |
| [0019](0019-the-ui-is-a-local-minimal-api-with-static-pages.md) | The UI is a local minimal API with static pages | accepted | 2026-11-26 |
| [0020](0020-adding-a-project-starts-from-an-analysis-of-the-folder.md) | Adding a project starts from an analysis of the folder | accepted | 2026-11-26 |
| [0021](0021-start-the-azure-cli-by-its-full-path-import-is-read-only.md) | Start the Azure CLI by its full path; import is read only | accepted | 2026-11-26 |
| [0022](0022-rename-the-product-to-autopilot.md) | Rename the product to Autopilot | accepted | 2026-11-27 |
| [0023](0023-the-ui-needs-no-sign-in-on-this-computer.md) | The UI needs no sign-in on this computer | accepted | 2026-11-27 |
| [0024](0024-unattended-pool-pool-master-and-integration-branch.md) | Unattended pool, pool master and integration branch | accepted | 2026-11-28 |
| [0025](0025-external-systems-are-tools-of-the-agent-built-when-someone.md) | External systems are tools of the agent, built when someone asks | accepted | 2026-11-28 |
| [0026](0026-pool-tasks-do-not-wait-for-each-other-s-files-conflicts-are.md) | Pool tasks do not wait for each other's files; conflicts are resolved before the gate | accepted | 2026-11-29 |
| [0027](0027-a-task-is-not-triaged-while-its-dependency-is-still-open.md) | A task is not triaged while its dependency is still open | accepted | 2026-11-29 |
| [0028](0028-a-big-task-runs-as-vertical-slices-on-one-branch-not-as-new.md) | A big task runs as vertical slices on one branch, not as new items | accepted | 2026-11-29 |
| [0029](0029-review-findings-need-evidence-and-code-drops-the-rest.md) | Review findings need evidence, and code drops the rest | accepted | 2026-12-03 |
| [0031](0031-the-approval-tier-of-a-change-is-advice-computed-from-its-paths.md) | The approval tier of a change is advice, computed from its paths | accepted | 2026-12-03 |
| [0030](0030-knowledge-base-changes-go-to-a-kb-updates-branch-and-a-draft-pull-request.md) | Knowledge base changes go to a kb/updates branch and a draft pull request | accepted | 2026-11-28 |
| [0032](0032-a-secret-goes-only-to-its-own-host-checked-in-code.md) | A secret goes only to its own host, checked in code | accepted | 2026-12-03 |
| [0033](0033-task-events-go-to-another-system-through-a-command-hook-and-an-outbox.md) | Task events go to another system through a command hook and an outbox | accepted | 2026-12-03 |
| [0034](0034-a-gate-command-that-times-out-is-an-infrastructure-stop-not-a-task-failure.md) | A gate command that times out is an infrastructure stop, not a task failure | accepted | 2026-12-03 |
| [0035](0035-line-comments-on-a-diff-are-mirrored-to-azure-devops-and-start-a-rework-only-after-a-confirm.md) | Line comments on a diff are mirrored to Azure DevOps and start a rework only after a confirm | accepted | 2026-12-03 |
| [0036](0036-in-autopilot-mode-a-question-the-answer-did-not-settle-gets-its-default-instead-of-a-park.md) | In Autopilot mode a question the answer did not settle gets its default instead of a park | accepted | 2026-12-05 |
| [0037](0037-a-failed-helper-run-or-a-held-lock-does-not-use-a-tasks-retry.md) | A failed helper run or a held lock does not use a task's retry | accepted | 2026-12-05 |
| [0038](0038-several-build-and-test-commands-as-one-chained-line.md) | Several build and test commands as one chained line | proposed | 2026-12-02 |
| [0039](0039-knowledge-has-a-size-capped-quickstart-and-a-generated-fix-index.md) | Knowledge has a size-capped quickstart and a generated fix index | proposed | 2026-12-04 |
| [0040](0040-knowledge-keeper-prompt-changes-pass-a-held-out-check-run-by-the-reviewer.md) | Knowledge keeper prompt changes pass a held-out check run by the reviewer | proposed | 2026-12-04 |
| [0041](0041-review-severity-only-important-findings-block.md) | Review severity: only important findings block | proposed | 2026-12-03 |
| [0042](0042-the-quickstart-entry-is-first-and-changed-only-through-keeper-proposals.md) | The quickstart entry is placed first and changed only through keeper proposals | proposed | 2026-12-04 |
| [0043](0043-runner-failure-kind-is-additive.md) | Runner failure kind is additive; the error text stays | proposed | 2026-12-03 |
| [0044](0044-a-dependent-waits-for-its-root-and-is-parked-only-when-the-root-is-left-for-a-person.md) | A dependent waits for its root and is parked only when the root is left for a person | accepted | 2026-12-05 |
| [0045](0045-the-master-decision-limit-is-a-sliding-window-that-holds-tasks-in-the-queue.md) | The master decision limit is a sliding window that holds tasks in the queue | accepted | 2026-12-05 |
| [0046](0046-a-task-has-a-total-budget-and-a-final-outcome-without-a-person.md) | A task has a total budget and a final outcome without a person | accepted | 2026-12-05 |
| [0047](0047-git-reads-run-in-process-with-libgit2.md) | Git reads run in-process with libgit2 | accepted | 2026-12-06 |
| [0048](0048-unreached-task-merges-are-carried-into-a-new-integration-branch.md) | Unreached task merges are carried into a new integration branch | accepted | 2026-12-05 |
| [0049](0049-the-implementer-may-git-rm-files-inside-its-writable-paths.md) | The implementer may git rm files inside its writable paths | accepted | 2026-12-06 |
| [0050](0050-the-pool-takes-no-new-task-while-too-many-wait-for-you.md) | The pool takes no new task while too many tasks wait for you | accepted | 2026-12-06 |
| [0051](0051-a-merge-that-finds-the-integration-branch-checked-out-is-not-a-failure-of-the-task.md) | A merge that finds the integration branch checked out is not a failure of the task | accepted | 2026-12-06 |
| [0052](0052-the-gate-does-not-build-for-a-rejection-it-already-knows.md) | The gate does not build for a rejection it already knows, a cut-off test run is not judged, and waiting is not the task's time | accepted (decision 2 is replaced for a fix round that commits nothing by [0239](0239-an-unchanged-fix-round-is-rerun-once-with-the-finding-first.md)) | 2026-12-06 |
| [0053](0053-the-pool-renumbers-a-task-adr-when-its-number-is-taken.md) | The pool renumbers a task's ADR when its number is taken | accepted | 2026-12-06 |
| [0054](0054-the-self-check-writes-task-signals-and-the-master-decides-once-per-problem.md) | The self-check writes task signals, and the master decides once per problem | accepted | 2026-12-06 |
| [0055](0055-a-scheduled-run-may-call-the-autopilot-cli-of-its-own-project.md) | A scheduled run may call the Autopilot CLI of its own project | accepted | 2026-12-06 |
| [0056](0056-a-small-change-after-a-passed-gate-is-a-delta-attempt-on-the-gated-head.md) | A small change after a passed gate is a delta attempt on the gated head | accepted | 2026-12-06 |
| [0057](0057-a-scheduled-run-may-add-process-improvement-tasks-and-read-its-run-folders.md) | A scheduled run may add process-improvement tasks, move them in the pool and read its run folders | accepted | 2026-12-06 |
| [0091](0091-built-in-paths-that-always-need-a-person.md) | Built-in paths that always need a person | accepted | 2026-12-06 |
| [0086](0086-a-rewritten-task-starts-from-base-and-a-red-base-or-a-usage-limit-is-not-an-attempt.md) | A rewritten task starts from base, and a red base or a usage limit is not an attempt | accepted | 2026-12-06 |
| [0240](0240-a-rebuild-re-applies-the-tasks-own-diff-and-a-revert-of-the-base-is-a-defect.md) | A rebuild re-applies the task's own diff, and a revert of the base's later work is a pipeline defect | accepted | 2026-12-20 |
| [0087](0087-a-project-key-can-be-renamed-and-the-old-key-stays-as-an-alias.md) | A project key can be renamed and the old key stays as an alias | accepted | 2026-12-06 |
| [0071](0071-slice-and-conflict-checks-follow-the-gate-affected-selection.md) | Slice and conflict checks follow the gate's affected selection, and docs-only changes run the build with no tests | accepted | 2026-12-07 |
| [0070](0070-windows-host-exit-codes-are-an-infrastructure-stop.md) | Windows host exit codes are an infrastructure stop, not a task failure | accepted | 2026-12-07 |
| [0093](0093-agents-do-not-loop-on-a-test-suite-longer-than-the-shell-limit.md) | Agents do not loop on a test suite longer than the shell limit | accepted | 2026-12-08 |
| [0092](0092-tests-are-extended-not-multiplied-and-the-gate-warns-over-a-test-line-budget.md) | Tests are extended, not multiplied, and the gate warns over a test-line budget | accepted | 2026-12-08 |
| [0088](0088-a-person-labelled-consolidation-task-may-lower-the-test-count.md) | A task labelled consolidation by a person may lower the test count | accepted | 2026-12-07 |
| [0090](0090-the-task-hours-budget-counts-active-time-only.md) | The task hours budget counts active time only | accepted | 2026-12-07 |
| [0089](0089-the-github-issue-of-a-merged-task-is-commented-and-closed-when-switched-on.md) | The GitHub issue of a merged task is commented and closed when switched on | accepted | 2026-12-07 |
| [0072](0072-gate-presets-and-label-only-per-task-limits.md) | Gate presets and label-only per-task limits | accepted | 2026-12-07 |
| [0061](0061-a-task-may-limit-its-own-paths-and-the-merge-gate-enforces-them.md) | A task may limit its own paths and the merge gate enforces them | accepted | 2026-12-06 |
| [0062](0062-triage-does-not-ask-the-pool-master-again-what-it-answered.md) | Triage does not ask the pool master again what it answered, and a person's step after the merge is not a blocker | accepted | 2026-12-06 |
| [0064](0064-adr-and-decision-numbers-come-from-a-counter-in-the-workspace-database.md) | ADR and decision numbers come from a counter in the workspace database | accepted | 2026-12-06 |
| [0060](0060-a-changed-task-text-starts-the-next-attempt-clean.md) | A changed task text starts the next attempt clean from the base | accepted | 2026-12-06 |
| [0058](0058-a-continued-attempt-starts-from-green-only-when-a-check-failed-after-it.md) | A continued attempt starts from the green commit only when a check failed after it | accepted | 2026-12-06 |
| [0059](0059-in-autopilot-mode-the-master-decides-the-process-improvement-inbox-question.md) | In Autopilot mode the master decides the process-improvement Inbox question | accepted | 2026-12-06 |
| [0063](0063-in-autopilot-mode-the-master-closes-the-junk-the-weekly-check-finds.md) | In Autopilot mode the master closes the junk the weekly check finds | accepted | 2026-12-06 |
| [0065](0065-tasks-merged-into-an-unfinished-integration-branch-are-carried-into-the-next-one.md) | Tasks merged into an unfinished integration branch are carried into the next one | proposed | 2026-12-06 |
| [0067](0067-the-pool-can-move-itself-to-a-newer-green-build-of-main.md) | The pool can move itself to a newer green build of main | proposed | 2026-12-06 |
| [0066](0066-documentation-does-not-count-as-code-in-the-test-change-rule.md) | Documentation does not count as code in the test-change rule | accepted | 2026-12-06 |
| [0068](0068-a-slow-test-suite-can-be-left-to-the-merge-gate.md) | A slow test suite can be left to the merge gate | accepted | 2026-12-07 |
| [0069](0069-after-a-resolved-conflict-only-the-build-runs-and-the-gate-runs-the-tests.md) | After a resolved conflict only the build runs; the gate runs the tests | accepted | 2026-12-07 |
| [0074](0074-the-pool-uses-several-claude-code-sign-ins-in-turn.md) | The pool uses several Claude Code sign-ins in turn | accepted | 2026-12-07 |
| [0075](0075-the-pool-finishes-started-tasks-before-it-starts-new-ones.md) | The pool finishes started tasks before it starts new ones | accepted | 2026-12-07 |
| [0080](0080-the-copies-of-tracker-items-follow-the-live-list.md) | The copies of tracker items follow the live list | accepted | 2026-12-07 |
| [0078](0078-a-tracker-names-its-done-states-and-a-tracker-state-alone-proves-no-pipeline-step.md) | A tracker names its done states, and a tracker state alone proves no pipeline step | accepted | 2026-12-07 |
| [0073](0073-task-events-are-written-back-to-the-tracker-item-through-a-built-in-connector.md) | Task events are written back to the tracker item through a built-in connector | accepted | 2026-12-07 |
| [0085](0085-releases-can-come-from-branches-that-match-a-pattern.md) | Releases can come from branches that match a pattern | accepted | 2026-12-08 |
| [0081](0081-inbox-question-dismissals-live-in-the-workspace-database.md) | Inbox question dismissals live in the workspace database | accepted | 2026-12-07 |
| [0095](0095-pipeline-steps-take-software-factory-names.md) | The pipeline steps take software factory names | accepted | 2026-12-08 |
| [0099](0099-related-projects-are-read-only-copies-at-the-base-branch.md) | Related projects are read-only copies at the base branch | accepted | 2026-12-08 |
| [0115](0115-without-done-states-a-tracker-uses-the-built-in-list-to-leave-finished-items-out.md) | Without doneStates a tracker uses the built-in list to leave finished items out | accepted | 2026-12-08 |
| [0100](0100-tests-and-foreign-migrations-cannot-touch-the-live-workspace-database.md) | Tests and foreign migrations cannot touch the live workspace database | accepted | 2026-12-08 |
| [0094](0094-tracker-work-items-are-grouped-under-their-parents.md) | Tracker work items are grouped under their parents | accepted | 2026-12-08 |
| [0098](0098-the-workspace-is-a-git-repository-for-settings-only.md) | The workspace is a git repository for settings only | accepted | 2026-12-08 |
| [0096](0096-a-planner-proposes-depends-on-links-and-code-refuses-circles.md) | A planner proposes depends-on links and code refuses circles | accepted | 2026-12-08 |
| [0101](0101-the-github-intake-is-a-built-in-automation-not-a-part-of-the-pool-loop.md) | The GitHub intake is a built-in automation, not a part of the pool loop | accepted | 2026-12-08 |
| [0104](0104-every-agent-gets-the-project-skill-kept-with-the-settings.md) | Every agent gets the project skill, which is kept with the project settings | proposed | 2026-12-08 |
| [0102](0102-a-pool-run-covers-one-release-with-its-own-integration-branch.md) | A pool run covers one release, fixed at start, with its own integration branch | accepted | 2026-12-07 |
| [0105](0105-a-new-project-is-set-up-from-its-repository.md) | A new project is set up from its repository | proposed | 2026-12-08 |
| [0106](0106-pull-requests-are-checked-by-a-build-the-full-test-suite-runs-nightly-on-main.md) | Pull requests are checked by a build; the full test suite runs nightly on main and a red night becomes an issue | superseded by 0164 | 2026-12-08 |
| [0108](0108-affected-checks-build-uncovered-projects-and-say-when-no-test-covers-a-change.md) | Affected checks build changed projects the build misses and say when no test covers a change | accepted | 2026-12-08 |
| [0109](0109-agents-and-gate-commands-run-as-a-separate-local-windows-user.md) | Agents and gate commands run as a separate local Windows user | proposed | 2026-12-08 |
| [0110](0110-task-lifecycle-events-are-recorded-once-and-tell-the-task-source-through-one-write-back.md) | Task lifecycle events are recorded once and tell the task source through one write-back | proposed | 2026-12-08 |
| [0111](0111-the-separate-agent-user-plan-is-computed-and-printed-never-applied.md) | The separate agent user's access rules are planned and printed, not applied | proposed | 2026-12-08 |
| [0112](0112-a-successful-intake-run-report-stays-on-the-automations-page-and-out-of-the-inbox.md) | A successful intake run report stays on the Automations page and out of the Inbox | accepted | 2026-12-08 |
| [0113](0113-the-pool-master-closes-a-task-that-is-already-done-with-the-proof.md) | The pool master closes a task that is already done, with the proof | proposed | 2026-12-08 |
| [0114](0114-uncertain-naming-findings-are-asked-not-defaulted.md) | Uncertain naming findings are asked, not defaulted | proposed | 2026-12-08 |
| [0116](0116-intake-github-autoqueue-is-a-per-source-key-the-project-autoqueue-guards-it.md) | `intake.github.autoQueue` is a per-source key; the project-level `autoQueue` guards it | accepted | 2026-12-08 |
| [0118](0118-a-project-can-keep-its-knowledge-in-the-workspace-instead-of-the-repository.md) | A project can keep its knowledge in the workspace instead of the repository | accepted | 2026-12-08 |
| [0117](0117-a-research-run-reads-only-private-folders-a-person-approved-in-the-workspace.md) | A research run reads only private folders a person approved in the workspace | accepted | 2026-12-08 |
| [0119](0119-an-auto-accepted-code-style-rule-goes-into-the-workspace-knowledge-store.md) | An auto-accepted code style rule goes into the workspace knowledge store | accepted | 2026-12-08 |
| [0121](0121-a-merged-pull-request-titled-with-the-task-number-also-counts-as-released.md) | A merged pull request titled with the task number also counts as released | proposed | 2026-12-08 |
| [0123](0123-tracker-comments-are-untrusted-prompt-data.md) | Comments of a tracker item are untrusted prompt data | accepted (the per-comment cap of 2000 characters is replaced by [0215](0215-the-comments-of-a-tracker-item-are-capped-as-a-whole-newest-first.md)) | 2026-12-08 |
| [0124](0124-the-integration-branch-is-pushed-after-each-task-merge-and-a-moved-remote-copy-is-never-overwritten.md) | The integration branch is pushed after each task merge, and a moved remote copy is never overwritten | accepted | 2026-12-08 |
| [0126](0126-the-publisher-of-a-run-is-chosen-independently-of-the-work-item-source.md) | The publisher of a run is chosen independently of the work item source | accepted | 2026-12-08 |
| [0127](0127-a-usage-limit-pauses-the-whole-pool-before-any-step-start-and-does-not-count-against-the-budget.md) | A usage limit pauses the whole pool before any step start and does not count against the budget | accepted | 2026-12-08 |
| [0128](0128-repository-agent-files-can-be-chosen-one-by-one.md) | Repository agent files can be chosen one by one | accepted | 2026-12-08 |
| [0129](0129-the-workspace-home-folder-is-read-into-agent-prompts-after-project-knowledge.md) | The workspace home folder is read into agent prompts after project knowledge | accepted | 2026-12-09 |
| [0130](0130-tests-that-fail-on-the-base-too-do-not-reject-a-change.md) | Tests that fail on the base too do not reject a change | accepted | 2026-12-08 |
| [0131](0131-an-answered-needs-human-triage-stays-current-when-the-branch-moves.md) | An answered needs-human triage stays current when the branch moves | superseded by 0212 | 2026-12-09 |
| [0132](0132-tracker-copies-can-be-named-by-the-trackers-number.md) | Tracker copies can be named by the tracker's number | accepted | 2026-12-09 |
| [0133](0133-a-task-that-is-a-question-is-investigated-read-only-before-anything-is-decided.md) | A task that is a question is investigated read-only before anything is decided | accepted | 2026-12-09 |
| [0134](0134-the-rule-file-secret-check-looks-at-values-not-words.md) | The rule-file secret check looks at values, not words | accepted | 2026-12-09 |
| [0135](0135-one-setting-names-the-trackers-in-progress-and-done-states.md) | One setting names the tracker's in-progress and done states | accepted | 2026-12-09 |
| [0136](0136-the-size-limits-skip-the-tasks-own-mockup-and-documentation-and-triage-refuses-a-plan-the-gate-cannot-hold.md) | The size limits skip the task's own mockup and documentation, and triage refuses a plan the gate cannot hold | accepted | 2026-12-09 |
| [0138](0138-a-finished-task-gets-one-built-in-final-comment-on-its-tracker-item.md) | A finished task gets one built-in final comment on its tracker item | accepted | 2026-12-09 |
| [0137](0137-a-triaged-task-gets-one-tracker-comment-with-the-understanding-the-plan-and-how-to-test.md) | A triaged task gets one tracker comment with the understanding, the plan and how to test | accepted | 2026-12-09 |
| [0140](0140-an-empty-tracker-list-keeps-the-open-copies.md) | An empty tracker list keeps the open copies | accepted | 2026-12-09 |
| [0141](0141-a-project-can-have-its-own-azure-cli-config-folder.md) | A project can have its own Azure CLI config folder | accepted | 2026-12-09 |
| [0142](0142-a-path-pattern-can-take-matches-back-with-an-exclamation-mark.md) | A path pattern can take matches back with an exclamation mark | accepted | 2026-12-10 |
| [0152](0152-the-full-pipeline-runs-two-review-rounds-security-detectors-and-hands-off-to-the-pool-merge.md) | The full pipeline runs two review rounds and the security detectors, and hands off to the pool merge | accepted | 2026-12-10 |
| [0149](0149-doctor-names-the-signed-in-account-and-saves-its-last-result.md) | Doctor names the signed-in account and saves its last result | accepted | 2026-12-10 |
| [0150](0150-defaults-come-from-the-detected-stack-and-only-set-values-are-written.md) | Defaults come from the detected stack and only set values are written to autopilot.json | accepted | 2026-12-10 |
| [0148](0148-task-close-records-the-merged-pull-request.md) | Task close records the merged pull request, and a closed task never waits | accepted | 2026-12-10 |
| [0145](0145-the-configured-remote-is-used-everywhere-and-saved-only-when-chosen.md) | The configured remote is used everywhere and saved only when it was chosen | accepted | 2026-12-10 |
| [0147](0147-the-publisher-in-the-settings-changes-only-by-an-explicit-choice.md) | The publisher in the settings changes only by an explicit choice | accepted | 2026-12-10 |
| [0143](0143-azure-devops-default-tag-per-project-and-a-resolved-assigned-to-query.md) | Azure DevOps gets a default tag per project and an "assigned to" query with the resolved identity | accepted | 2026-12-10 |
| [0154](0154-review-findings-get-an-outcome-and-tasks-a-round-count-from-data-we-already-keep.md) | Review findings get an outcome and tasks a round count, from data we already keep | accepted | 2026-12-11 |
| [0153](0153-a-later-review-round-reads-only-the-fix.md) | A later review round reads only the fix since the previous round | accepted | 2026-12-11 |
| [0155](0155-the-agent-identity-defaults-to-the-repository-git-author-shown-in-setup.md) | The agent identity defaults to the repository's git author, shown in setup | accepted | 2026-12-11 |
| [0156](0156-triage-puts-a-detailed-description-into-its-comment-never-into-the-item-s-description.md) | Triage puts a detailed description into its comment, never into the item's Description | accepted | 2026-12-12 |
| [0158](0158-the-pipeline-has-five-steps-with-a-who-badge-per-sub-step.md) | The pipeline has five steps, with a who badge per sub-step | accepted | 2026-12-12 |
| [0159](0159-a-ui-task-publishes-before-and-after-proof.md) | A UI task publishes before and after proof | accepted | 2026-12-12 |
| [0160](0160-a-pool-that-stops-uncleanly-leaves-a-line-and-a-heartbeat-of-its-own.md) | A pool that stops uncleanly leaves a line, and its heartbeat has a timer of its own | accepted | 2026-12-12 |
| [0161](0161-a-failed-test-in-an-untouched-file-is-rerun-alone-up-to-three-times-and-the-pool-triages-an-edited-text-once.md) | A failed test in an untouched file is rerun alone up to three times, and the pool triages an edited text once | accepted | 2026-12-12 |
| [0162](0162-the-gate-says-when-the-base-is-red-and-names-the-test-assemblies-it-skips.md) | The gate says when the base is red, and names the test assemblies it skips | accepted | 2026-12-12 |
| [0163](0163-a-reviewer-finding-outside-the-writable-paths-becomes-a-note.md) | A reviewer finding outside the writable paths becomes a note | accepted | 2026-12-13 |
| [0164](0164-pull-requests-and-main-run-the-fast-tests-the-end-to-end-classes-stay-nightly.md) | Pull requests and main run the fast tests; the end-to-end classes stay nightly | accepted | 2026-12-12 |
| [0165](0165-an-affected-gate-run-leaves-the-end-to-end-test-classes-to-the-post-merge-and-nightly-runs.md) | An affected gate run leaves the end-to-end test classes to the post-merge and nightly runs | accepted | 2026-12-13 |
| [0166](0166-depends-on-labels-on-the-copy-of-a-tracker-item-are-honoured-and-survive-sync.md) | depends-on labels on the copy of a tracker item are honoured by the pool and survive sync | accepted | 2026-12-13 |
| [0167](0167-the-first-pipeline-step-is-triage-with-no-sub-step-and-keeps-the-id-intake.md) | The first pipeline step is Triage, with no sub-step, and keeps the id intake | accepted | 2026-12-13 |
| [0168](0168-a-gate-check-runs-between-its-start-and-its-result-and-red-commit-txt-belongs-to-one-attempt.md) | A gate check runs between its start and its result, and red-commit.txt belongs to one attempt | accepted | 2026-12-13 |
| [0169](0169-the-deployed-check-reads-the-commit-an-environment-runs-through-the-projects-command.md) | The deployed check reads the commit an environment runs through the project's command | accepted | 2026-12-13 |
| [0170](0170-autopilot-runs-the-project-check-after-deploy-and-never-deploys.md) | Autopilot runs the project's check after a deploy and never deploys | accepted | 2026-12-13 |
| [0182](0182-the-persons-decision-is-worked-out-from-what-happened-to-the-change.md) | The person's decision is worked out from what happened to the change | accepted | 2026-12-15 |
| [0186](0186-a-stored-setting-either-acts-or-is-marked-planned-and-hidden.md) | A stored setting either acts or is marked planned and hidden | accepted | 2026-12-15 |
| [0183](0183-the-merge-gate-secret-detector-judges-the-value-and-names-the-line.md) | The merge gate secret detector judges the value and names the line | accepted | 2026-12-15 |
| [0184](0184-triage-record-local-re-triages-with-a-local-answer-and-writes-nothing-to-the-tracker.md) | `triage --record local` re-triages with a local answer and writes nothing to the tracker | accepted | 2026-12-15 |
| [0190](0190-a-pool-run-owns-its-agent-and-gate-processes.md) | A pool run owns its agent and gate processes and ends them when it stops | accepted | 2026-12-16 |
| [0176](0176-a-test-command-scoped-by-the-diff-is-not-cached-as-a-base-and-its-counts-are-not-compared.md) | A test command scoped by the diff is not cached as a base and its counts are not compared | superseded by 0185 | 2026-12-14 |
| [0185](0185-a-test-command-scoped-by-the-diff-is-compared-in-the-projects-both-runs-tested.md) | A test command scoped by the diff is compared in the projects both runs tested | accepted | 2026-12-15 |
| [0188](0188-the-stayhuman-default-is-every-category-triage-reserves.md) | The stayHuman default is every category triage reserves | superseded by 0214 | 2026-12-15 |
| [0189](0189-a-test-that-passes-only-on-a-rerun-is-a-warning-and-a-repeat-files-one-fix-task.md) | A test that passes only on a rerun is a warning, and a repeat files one fix task | accepted | 2026-12-15 |
| [0175](0175-the-azure-devops-intake-is-a-built-in-automation.md) | The Azure DevOps intake is a built-in automation | accepted | 2026-12-13 |
| [0157](0157-a-project-can-open-a-normal-pull-request-instead-of-a-draft.md) | A project can open a normal pull request instead of a draft | accepted | 2026-12-12 |
| [0174](0174-a-project-can-give-its-agents-mcp-servers-from-its-mcp-json-with-tools-allowed-per-step.md) | A project can give its agents MCP servers from its .mcp.json, with tools allowed per step | accepted | 2026-12-13 |
| [0171](0171-a-schedules-extra-commands-belong-to-that-schedule.md) | A schedule's extra commands belong to that schedule | accepted | 2026-12-13 |
| [0187](0187-test-and-gate-children-get-a-fake-profile-and-agents-do-not-read-secret-files.md) | Test and gate children get a fake profile, and agents do not read secret files | accepted | 2026-12-15 |
| [0191](0191-a-test-change-counts-only-if-a-test-fails-on-the-base.md) | A test change counts only if a test fails on the base | accepted | 2026-12-15 |
| [0193](0193-pool-locks-are-leases-and-multi-statement-state-changes-run-in-one-transaction.md) | Pool locks are leases, and a multi-statement state change runs in one transaction | accepted | 2026-12-15 |
| [0195](0195-an-agent-run-can-use-an-api-key-bedrock-or-vertex-next-to-the-subscription.md) | An agent run can use an API key, Bedrock or Vertex next to the subscription | accepted | 2026-12-16 |
| [0196](0196-autopilot-is-installed-and-updated-from-nuget-org-with-a-release-per-version-tag.md) | Autopilot is installed and updated from NuGet.org, with a release per version tag | accepted | 2026-12-16 |
| [0197](0197-the-github-publisher-pushes-the-task-branch-and-opens-one-pull-request-per-task-with-gh.md) | The github publisher pushes the task branch and opens one pull request per task with gh | accepted (the no-auto-merge rule is replaced by [0235](0235-opt-in-auto-merge-of-pull-requests-without-risk-paths.md)) | 2026-12-16 |
| [0199](0199-a-draft-gets-a-free-adr-number-when-it-is-published.md) | A draft gets a free ADR number when it is published | accepted | 2026-12-16 |
| [0200](0200-the-integration-pull-request-can-start-fix-rounds-from-allow-listed-review-comments-and-red-checks.md) | The integration pull request can start fix rounds from allow-listed review comments and red checks | accepted | 2026-12-16 |
| [0201](0201-workspace-tables-columns-and-indexes-are-made-only-by-numbered-migrations.md) | Workspace tables, columns and indexes are made only by numbered migrations | accepted | 2026-12-16 |
| [0202](0202-one-model-of-a-task-run-runstatemachine-and-pipelinerunstore.md) | One model of a task run: RunStateMachine and PipelineRunStore | accepted | 2026-12-16 |
| [0203](0203-a-changed-assertion-of-an-existing-test-is-held-for-a-person-not-rejected.md) | A changed assertion of an existing test is held for a person, not rejected | accepted | 2026-12-16 |
| [0204](0204-a-task-put-into-the-pool-starts-a-run-when-none-is-alive.md) | A task put into the pool starts a run when none is alive | accepted | 2026-12-16 |
| [0205](0205-every-push-to-main-publishes-the-next-patch-version-to-nuget-org.md) | Every push to main publishes the next patch version to NuGet.org | accepted | 2026-12-16 |
| [0206](0206-a-tracker-opens-a-draft-pull-request-and-posts-a-review-through-one-connector.md) | A tracker opens a draft pull request and posts a review through one connector | accepted | 2026-12-17 |
| [0207](0207-in-autopilot-mode-the-master-reviews-questions-on-arrival-and-defers-only-by-rule.md) | In Autopilot mode the master reviews questions on arrival and defers only by rule | accepted | 2026-12-17 |
| [0225](0225-a-scheduled-job-that-cannot-open-the-workspace-leaves-a-failure-file.md) | A scheduled job that cannot open the workspace leaves a failure file | accepted | 2026-12-17 |

Numbers of records converted from `DECISIONS.md`: D-001 to D-011 are 0001 to 0011, and D-012 to D-025
are 0015 to 0028, because 0012 to 0014 were taken by new records. Each converted record names its D number
in its Context.
| [0213](0213-closeonmerge-also-comments-the-pull-request-on-the-issue-when-it-opens.md) | closeOnMerge also comments the pull request on the issue when it opens | accepted | 2026-12-17 |
| [0214](0214-the-stayhuman-default-depends-on-autopilot-mode-and-a-not-run-review-is-retried.md) | The stayHuman default depends on Autopilot mode, and a not-run review is retried | accepted | 2026-12-17 |
| [0209](0209-the-same-unrecognised-runner-error-in-two-tasks-within-an-hour-pauses-the-pool.md) | The same unrecognised runner error in two tasks within an hour pauses the pool | accepted | 2026-12-17 |
| [0215](0215-the-comments-of-a-tracker-item-are-capped-as-a-whole-newest-first.md) | The comments of a tracker item are capped as a whole, newest first | accepted | 2026-12-18 |
| [0216](0216-a-new-worktree-is-built-once-before-the-agent-and-a-stall-never-blocks-a-file-write.md) | A new worktree is built once before the agent, and a stall never blocks a file write | accepted | 2026-12-18 |
| [0219](0219-windows-jobs-are-installed-from-an-xml-definition-with-a-working-directory.md) | Windows jobs are installed from an XML definition with a working directory | accepted | 2026-12-18 |
| [0220](0220-url-arguments-are-allowed-by-host-and-task-add-titles-may-contain-colons.md) | URL arguments are allowed by host, and task add titles may contain colons | accepted | 2026-12-18 |
| [0221](0221-an-agent-may-read-its-own-sessions-tool-results-folder.md) | An agent may read its own session's tool-results folder | accepted | 2026-12-18 |
| [0224](0224-a-schedule-may-get-web-tools-with-a-required-webfetch-host-list.md) | A schedule may get web tools, with a required WebFetch host list | accepted | 2026-12-18 |
| [0226](0226-a-persons-answer-lifts-the-masters-security-deferral.md) | A person's answer lifts the master's security deferral | accepted | 2026-12-18 |
| [0230](0230-a-task-has-at-most-one-open-pull-request-on-github.md) | A task has at most one open pull request on GitHub | accepted | 2026-12-19 |
| [0232](0232-a-workspace-migration-is-preceded-by-a-database-backup.md) | A workspace migration is preceded by a database backup | accepted | 2026-12-19 |
| [0235](0235-opt-in-auto-merge-of-pull-requests-without-risk-paths.md) | Opt-in auto-merge of pull requests that touch no risk path | accepted | 2026-12-20 |
| [0236](0236-the-gate-can-run-a-narrow-test-set-and-leave-the-full-suite-to-ci.md) | The gate can run a narrow test set and leave the full suite to CI | accepted | 2026-12-20 |
| [0237](0237-strict-overlap-mode-orders-the-queue-and-waits-for-published-tasks.md) | Strict overlap mode orders the queue, waits for published tasks and shows the plan | accepted | 2026-12-20 |
| [0239](0239-an-unchanged-fix-round-is-rerun-once-with-the-finding-first.md) | An unchanged fix round is rerun once with the finding first, and a reason parks the task as a question | accepted | 2026-12-20 |
| [0228](0228-generated-files-do-not-count-toward-the-size-limits-but-still-count-for-risk-paths.md) | Generated files do not count toward the size limits but still count for riskPaths | accepted | 2026-12-19 |
| [0229](0229-drafts-made-by-the-local-publisher-are-published-later-on-request-and-a-silent-local-publisher-is-warned-about.md) | Drafts made by the local publisher are published later on request, and a silent local publisher is warned about | accepted | 2026-12-19 |
| [0212](0212-a-needs-human-triage-waits-for-a-person-and-a-moved-branch-does-not-repeat-it.md) | A needs-human triage waits for a person, and a moved branch does not repeat it | accepted | 2026-12-17 |
| [0208](0208-an-answer-cannot-allow-a-change-on-a-blocked-path-and-a-finding-there-goes-to-a-person.md) | An answer cannot allow a change on a blocked path, and a finding there goes to a person | accepted | 2026-12-18 |
| [0227](0227-a-published-task-whose-pull-request-conflicts-with-main-is-put-back-in-the-pool.md) | A published task whose pull request conflicts with main is put back in the pool | accepted | 2026-12-18 |
