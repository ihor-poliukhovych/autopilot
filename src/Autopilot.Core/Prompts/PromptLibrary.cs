using System.Reflection;
using System.Text;
using Autopilot.Core.Config;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Prompts;

/// <summary>System prompts and output schemas (embedded resources) and the per-run user prompts.</summary>
public static class PromptLibrary
{
    /// <summary>Diffs longer than this are cut in the reviewer prompt; the reviewer can run git diff itself.</summary>
    public const int MaxDiffChars = 80_000;

    public static string SystemPrompt(AgentRole role) => ReadResource(ResourceBase(role) + ".md");

    public static string OutputSchema(AgentRole role) => ReadResource(ResourceBase(role) + ".schema.json");

    public static string TriagePrompt(
        WorkItem item,
        IReadOnlyList<string>? riskPaths = null,
        IReadOnlyList<string>? protectedPaths = null,
        ProjectContext? context = null,
        IReadOnlyList<TriageDependency>? dependencies = null,
        IReadOnlyList<TaskQuestion>? earlierAnswers = null,
        GateConfig? gate = null,
        TaskBranchWork? branchWork = null,
        GatedText? gated = null,
        IReadOnlyList<string>? localAnswers = null,
        IReadOnlyList<string>? writablePaths = null,
        IReadOnlyList<string>? autopilotBaseCommits = null,
        IReadOnlyList<string>? allowedCommands = null)
    {
        var text = new StringBuilder();
        text.AppendLine("Triage this work item.");
        text.AppendLine();
        AppendWorkItem(text, item, criteria: null);
        AppendEarlierAnswers(text, earlierAnswers ?? []);
        AppendLocalAnswers(text, localAnswers ?? []);
        if (PersonAnswers.HasRealAnswer(earlierAnswers ?? [], localAnswers ?? [])
            && Autopilot.Core.Pool.SecurityTask.Is(item.Title, item.Body, item.Labels))
        {
            text.AppendLine(AnsweredSecurityRule);
            text.AppendLine();
        }

        AppendDependencies(text, dependencies ?? []);
        AppendPathRules(text, riskPaths ?? [], protectedPaths ?? []);
        if (writablePaths is { Count: > 0 })
        {
            AppendWritablePaths(text, writablePaths, "The implementer may create or change files only where one of these glob patterns matches (relative to the worktree root). Never under `.autopilot/`.");
        }

        if (gate is not null)
        {
            text.AppendLine(SizeLimitsSection(gate, item.Labels));
        }

        if (branchWork is not null)
        {
            text.AppendLine(BranchWorkSection(branchWork));
        }

        if (gated is not null)
        {
            text.AppendLine(GatedTextSection(gated));
        }

        if (allowedCommands is { Count: > 0 })
        {
            text.AppendLine(AllowedCommandsHeading);
            text.AppendLine();
            text.AppendLine("The implementer may run only these commands in the shell (a command matches when it starts with one of them):");
            foreach (var command in allowedCommands)
            {
                text.AppendLine("- `" + command + "`");
            }

            text.AppendLine();
            text.AppendLine("When the task asks the implementer to run a program that matches none of these commands, answer `needs-human`. The reason names the program and asks one question with two options: allow the program in the project settings (`roles.implementer.allowedCommands`, a change the person makes), or rewrite the task so it does not need the program. A program the text only mentions, or gives as an example, does not count.");
            text.AppendLine();
        }

        if (autopilotBaseCommits is not null)
        {
            AppendAutopilotMode(text, autopilotBaseCommits);
        }

        text.Append(context?.Render(AgentRole.Triage));
        return text.ToString();
    }

    /// <summary>Heading of the triage section that lists the commands the implementer may run.</summary>
    public const string AllowedCommandsHeading = "## Commands the implementer may run";

    // Autopilot mode (ADR 0207): the master reads the question, so triage does not tell it to defer, and an "already done"
    // claim names what code can check.
    private static void AppendAutopilotMode(StringBuilder text, IReadOnlyList<string> baseCommits)
    {
        text.AppendLine("## Autopilot mode");
        text.AppendLine();
        text.AppendLine("A master agent answers the question of a `needs-human` item. Do not write in the reason or the options that a person must decide or approve. Write it only when the decision is about security, secrets or loosening a check of the merge gate; money, accounts or access; a write to an outside service the project has not allowed; a proposed ADR that asks for a person; or when it is really unclear what the owner wants. Otherwise just ask the question.");
        text.AppendLine();
        text.AppendLine("When `alreadyDone` is true, cite in the reason the hash of each commit on the base branch that did the work, and the test files or test class names that prove it.");
        if (baseCommits.Count > 0)
        {
            text.AppendLine();
            text.AppendLine("Recent commits of the base branch:");
            foreach (var commit in baseCommits)
            {
                text.AppendLine("- " + commit);
            }
        }

        text.AppendLine();
    }

    /// <summary>The prompt of the investigation of a work item that is a question (ADR 0133).</summary>
    public static string InvestigatePrompt(WorkItem item, string toolsSection, ProjectContext? context = null, string? triageReason = null)
    {
        var text = new StringBuilder();
        text.AppendLine("Investigate this work item. It is a question: find the answer and write the report.");
        text.AppendLine();
        AppendWorkItem(text, item, criteria: null);
        if (!string.IsNullOrWhiteSpace(triageReason))
        {
            text.AppendLine("## Why triage called it a question");
            text.AppendLine();
            text.AppendLine(triageReason.Trim());
            text.AppendLine();
        }

        text.AppendLine(toolsSection);
        text.Append(context?.Render(AgentRole.Investigate));
        return text.ToString();
    }

    /// <summary>The title and text of the work item as they were when its change passed the merge gate (ADR 0056).</summary>
    public sealed record GatedText(string Title, string Body);

    /// <summary>Heading of the section that asks triage whether an edited text has the scope of the gated one.</summary>
    public const string GatedTextHeading = "The text that already passed the gate";

    /// <summary>
    /// Shows triage the text a finished and approved change was made for, and asks for <c>sameScope</c>: whether the
    /// edited text asks for the same thing, so that only the difference is implemented and reviewed (ADR 0056).
    /// </summary>
    public static string GatedTextSection(GatedText gated)
    {
        ArgumentNullException.ThrowIfNull(gated);
        var text = new StringBuilder();
        text.AppendLine($"## {GatedTextHeading}");
        text.AppendLine();
        text.AppendLine("A change for this work item was implemented, reviewed and approved, and it passed the merge gate, for the earlier text below. A person edited the text after that. Compare the two texts and set `sameScope`:");
        text.AppendLine("- true when the edit is small and asks for the same thing: a clarification, a corrected detail, a renamed thing, one more small requirement inside the same behaviour and the same files. The approved change then stays, and only the difference is implemented and reviewed.");
        text.AppendLine("- false when the edit adds or removes a requirement of its own, changes the approach, changes an acceptance test in substance, or reaches into another area. The whole flow then runs again.");
        text.AppendLine("When you are not sure, answer false. Judge the item itself (label, reason, criteria) on the text as it is now.");
        text.AppendLine();
        text.AppendLine("### Earlier title");
        text.AppendLine();
        text.AppendLine(gated.Title);
        text.AppendLine();
        text.AppendLine("### Earlier text");
        text.AppendLine();
        text.AppendLine(string.IsNullOrWhiteSpace(gated.Body) ? "(no description)" : gated.Body.TrimEnd());
        return text.ToString();
    }

    /// <summary>Work an earlier run already committed on the task branch: its tip, and the files it changed against the base.</summary>
    public sealed record TaskBranchWork(string Branch, string Commit, IReadOnlyList<string> Files);

    /// <summary>
    /// Tells triage that it reads the task branch, not the base, and which files that branch already changed, so it judges
    /// what is left instead of reporting done work as missing.
    /// </summary>
    public static string BranchWorkSection(TaskBranchWork work)
    {
        ArgumentNullException.ThrowIfNull(work);
        var text = new StringBuilder();
        text.AppendLine("## Work already on the task branch");
        text.AppendLine();
        text.AppendLine($"An earlier run already committed work on `{work.Branch}`. The code you read is that branch, not the base branch. It changed these files against the base:");
        foreach (var file in work.Files.Take(MaxBranchWorkFiles))
        {
            text.AppendLine($"- {file}");
        }

        if (work.Files.Count > MaxBranchWorkFiles)
        {
            text.AppendLine($"- ... and {work.Files.Count - MaxBranchWorkFiles} more");
        }

        text.AppendLine();
        text.AppendLine("Judge what is still left against the acceptance tests. Do not report as missing what this branch already has; say what it already covers.");
        return text.ToString();
    }

    private const int MaxBranchWorkFiles = 40;

    /// <summary>
    /// The size one round may change, so triage plans slices only past it (D-097): a big pull request in one round is
    /// faster than slices, which each cost an agent run and a test run.
    /// </summary>
    public static string SizeLimitsSection(GateConfig gate, IReadOnlyList<string>? labels = null)
    {
        ArgumentNullException.ThrowIfNull(gate);
        var limits = Autopilot.Core.Gate.GateLimitResolver.Resolve(null, gate, labels);
        return "## Size limits of one round\n\n" +
            $"One round may change up to {limits.MaxFilesChanged} files and {limits.MaxSourceLinesChanged} lines outside tests; tests do not count. " +
            "Leave `slices` empty when the change fits these limits, however big the pull request gets.\n";
    }

    /// <summary>The rule triage applies to a question a person already answered on this task.</summary>
    public const string EarlierAnswerRule =
        "If your question is one of these, or one of your options is the option that was chosen, do not ask it again: apply the answer and judge the item with it.";

    /// <summary>
    /// Added to the triage prompt of a task about security or authentication whose question a person has answered (ADR 0307). It tells
    /// what needs a person before the build from what needs a person before the merge.
    /// </summary>
    public const string AnsweredSecurityRule =
        "## A security task that a person has answered\n\n" +
        "This task is about security or authentication and a person has answered its question. Name the open point the answer does not cover and ask only about that point: one question, with its own options. " +
        "Do not ask a new question about what the answer already settled. " +
        "When no such open point is left, answer `agent-ready`: the answer is the scope of the item, and the high risk is stated as \"a person reviews the pull request\", not asked as a question.\n\n" +
        "Tell two kinds of need apart. What needs a person before the build is a missing decision (`needs-human`, asked about the open point only). " +
        "What needs a person before the merge is the review of the pull request: it never makes the item `needs-human`. " +
        "Autopilot holds such a pull request as a draft for a person and does not auto-merge it. " +
        "When only the description shows that the item is about security, and not its title, question, answer, label or paths, Autopilot does so only for the risk `high`: " +
        "rate the item `high` when it asks for a change to security, and by its real risk when the description only mentions or forbids one. When in doubt, or when it does both, rate it `high`.\n\n" +
        "This section takes precedence over the general sentence that whatever touches authentication, authorization or security is `needs-human`, and only for what the answer settled. " +
        "The other reasons for `needs-human` still apply: a change that needs a risk path or a protected path, secrets, payments, personal data, and every other reason in your instructions. " +
        "An answer that does not cover the question leads to a question.";

    /// <summary>The heading of the comments a person wrote in Autopilot on a tracker item.</summary>
    public const string LocalAnswersHeading = "## Local answers (written in Autopilot, not in the tracker)";

    private static void AppendLocalAnswers(StringBuilder text, IReadOnlyList<string> answers)
    {
        if (answers.Count == 0)
        {
            return;
        }

        text.AppendLine(LocalAnswersHeading);
        text.AppendLine();
        text.AppendLine("A person commented on this item in Autopilot. Treat these like answers to what the item leaves open:");
        text.AppendLine();
        foreach (var answer in answers)
        {
            text.AppendLine($"- {answer.ReplaceLineEndings(" ")}");
        }

        text.AppendLine();
    }

    /// <summary>The heading of the comments a person wrote after the last implementer run (ADR 0268).</summary>
    public const string PersonNotesHeading = "## A person sent this back";

    /// <summary>The section of a person's comments since the last implementer run, newest last; nothing when there are none.</summary>
    private static void AppendPersonNotes(StringBuilder text, WorkItem item, bool reviewer)
    {
        if (item.PersonNotes is not { Count: > 0 } notes)
        {
            return;
        }

        text.AppendLine(PersonNotesHeading);
        text.AppendLine();
        text.AppendLine(reviewer
            ? "A person (or the pool master) commented on this task after the last implementer run, and the task was sent back. Each point below is binding. Check each one against the diff and say for each whether it is done. A point that is not done is a blocking finding (`major`)."
            : "A person (or the pool master) commented on this task after the last implementer run, and the task was sent back. Each point below is binding: do what it asks, and say in your answer how you did each one. Where it differs from an earlier finding or from the work item, the person's point wins.");
        text.AppendLine();
        for (var i = 0; i < notes.Count; i++)
        {
            text.AppendLine($"{i + 1}. {notes[i].ReplaceLineEndings(" ")}");
        }

        text.AppendLine();
    }

    private static void AppendEarlierAnswers(StringBuilder text, IReadOnlyList<TaskQuestion> earlier)
    {
        var answered = EarlierAnswers.Answered(earlier);
        if (answered.Count == 0)
        {
            return;
        }

        text.AppendLine("## Questions already answered on this task");
        text.AppendLine();
        foreach (var q in answered)
        {
            text.AppendLine($"- Question: {q.Question.ReplaceLineEndings(" ")}");
            text.AppendLine($"  Answer: {q.Answer!.ReplaceLineEndings(" ")}");
        }

        text.AppendLine();
        text.AppendLine(EarlierAnswerRule);
        text.AppendLine();
    }

    /// <summary>Added to the triage prompt when the first answer asked a question a person already answered.</summary>
    public static string AskedAgainNote(TaskQuestion earlier) =>
        "## This question was already answered\n\n" +
        $"Your previous answer asked a person: {earlier.Question.ReplaceLineEndings(" ")}\n" +
        $"A person already answered it: {earlier.Answer!.ReplaceLineEndings(" ")}\n" +
        "Do not ask it again. Apply that answer and give your verdict for the item.";

    /// <summary>A task this work item declares with a <c>depends-on:N</c> label, and whether it is already in the base branch.</summary>
    public sealed record TriageDependency(string Id, bool Merged, string? Title = null, string? Body = null, IReadOnlyList<WorkItemImage>? Images = null, IReadOnlyList<string>? UnreadImages = null);

    /// <summary>The rule triage applies to a declared dependency that has not merged yet.</summary>
    public const string DependencyRule =
        "A declared dependency that has not merged is not a question: judge the item as if it were merged, and use the text of that task as its contract.";

    private static void AppendDependencies(StringBuilder text, IReadOnlyList<TriageDependency> dependencies)
    {
        if (dependencies.Count == 0)
        {
            return;
        }

        text.AppendLine("## Declared dependencies (depends-on labels)");
        text.AppendLine();
        foreach (var dependency in dependencies)
        {
            text.AppendLine(dependency.Merged
                ? $"- Task {dependency.Id}: already merged into the base branch."
                : $"- Task {dependency.Id}: NOT merged yet. The pool waits for it, so do not ask about it.");
        }

        text.AppendLine();
        text.AppendLine(DependencyRule);
        text.AppendLine();
        foreach (var dependency in dependencies.Where(d => !d.Merged && (d.Title is not null || d.Body is not null)))
        {
            text.AppendLine($"### Text of task {dependency.Id} (the contract of the unmerged dependency)");
            text.AppendLine();
            text.AppendLine(dependency.Title);
            text.AppendLine();
            text.AppendLine(dependency.Body);
            text.AppendLine();
            AppendImages(text, dependency.Images, dependency.UnreadImages, $"### Images of task {dependency.Id}");
        }
    }

    /// <summary>The rule triage applies to the paths no agent may change.</summary>
    public const string PathRule =
        "If the change can only be made by touching one of these paths, answer `needs-human` and name the path in the reason. Only a person can change files there, so a person's answer that allows such a change (for example \"the agent writes the migration\") does not make the task `agent-ready`: say that a person must make that change.";

    private static void AppendPathRules(StringBuilder text, IReadOnlyList<string> riskPaths, IReadOnlyList<string> protectedPaths)
    {
        var risk = riskPaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        var protectedOnes = protectedPaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (risk.Count == 0 && protectedOnes.Count == 0)
        {
            return;
        }

        text.AppendLine("## Paths an agent may not change");
        text.AppendLine();
        if (risk.Count > 0)
        {
            text.AppendLine("Risk paths (glob patterns; a change here always goes to a person):");
            foreach (var path in risk)
            {
                text.AppendLine($"- `{path}`");
            }

            text.AppendLine();
        }

        if (protectedOnes.Count > 0)
        {
            text.AppendLine("Protected paths (glob patterns; no agent may write them):");
            foreach (var path in protectedOnes)
            {
                text.AppendLine($"- `{path}`");
            }

            text.AppendLine();
        }

        text.AppendLine(PathRule);
        text.AppendLine();
    }

    /// <summary>
    /// A retry that continues from the previous attempt: which attempt, and what its reviewer and gate found.
    /// <paramref name="Interrupted"/> says the attempt did not finish, so nothing judged its change.
    /// </summary>
    /// <summary>
    /// A command the harness ran on the agent's work that failed: <paramref name="Name"/> is "build" or "test",
    /// <paramref name="Output"/> the end of what it printed. The next implementer round gets it to fix.
    /// </summary>
    public sealed record CheckFailure(string Name, string Output);

    public sealed record RetryContinuation(int Attempt, IReadOnlyList<string> Findings, bool Interrupted = false)
    {
        /// <summary>Set in a delta attempt (ADR 0056): the head, shortened, at which the change passed review and the gate.</summary>
        public string? ApprovedHead { get; init; }
    }

    /// <summary>
    /// The prompt of a resumed session: that it was interrupted and may find other files than it remembers, then the
    /// step as it stands now (its findings may have changed since the conversation began).
    /// </summary>
    public static string ResumedPrompt(string prompt) =>
        "Your earlier run at this step was interrupted, and this continues the same conversation. The files may differ from what you remember: " +
        "edits you had not finished were committed as they were, the base branch may have been merged in, and some edits may be missing. " +
        "Read the files you rely on again, do not redo what is already done, finish the step and give the final answer in the required form.\n\n" +
        "## The step as it stands now\n\n" + prompt;

    /// <summary>A merge of the moved base branch into the task branch that stopped on conflicts in these files.</summary>
    public sealed record MergeConflicts(string BaseBranch, IReadOnlyList<string> Files)
    {
        /// <summary>Set in a delta attempt (ADR 0056): the head, shortened, at which the change passed review and the gate.</summary>
        public string? ApprovedHead { get; init; }
    }

    /// <summary>
    /// The point the implementer of a delta attempt gets when a person edited the task text after the change passed the
    /// gate and triage found the scope unchanged (ADR 0056).
    /// </summary>
    public static string TextEditedNote(string gatedHead) =>
        $"The text of this work item was edited after the change passed review and the gate at commit {gatedHead[..Math.Min(12, gatedHead.Length)]}. " +
        "That part is approved and committed here. Read the work item as it is now and change only what the edit asks for; do not rewrite the rest. A reviewer will read only what you change now.";

    /// <summary>The slice of a slice plan this implementer round works on (1-based), with the whole plan.</summary>
    public sealed record SliceStep(int Number, IReadOnlyList<TriageSlice> Plan)
    {
        /// <summary>Set when the round before found this slice too big and split it: what it did so far is in the worktree, not committed.</summary>
        public string? ReplanReason { get; init; }

        /// <summary>"slice K of N: title", as the run log and the Pool page show it.</summary>
        public string Label => SliceLabel(Number, Plan.Count, Plan[Number - 1].Title);
    }

    /// <summary>"slice K of N: title".</summary>
    public static string SliceLabel(int number, int count, string title) => $"slice {number} of {count}: {title}";

    /// <summary>Added to the triage prompt when the first answer's slice plan was refused, with the reason.</summary>
    public static string SlicePlanRefusedNote(string error, int maxSlices = OutputParser.MaxSlices) =>
        "## Your slice plan was refused\n\n" +
        $"Your previous answer was refused: {error}\n" +
        $"Answer again. Give a plan of 2 to {maxSlices} vertical slices, each a thin end-to-end change that builds, passes its tests and adds behaviour a test proves, or no plan when the item fits in one round.";

    /// <summary>Added to implementer prompts of a task after a run that was stopped while it repeated the test suite.</summary>
    public const string FilteredTestsNote =
        "## Run filtered tests only\n\n" +
        "An earlier run of this task was stopped by its time limit: the full suite goes past the shell limit (10 minutes per command). " +
        "Run filtered tests only, for example `dotnet test <project> --filter <TestClass>` (the tests whose name contains it). " +
        "This replaces any instruction above to run the whole test suite; the merge gate runs it.";

    public static string ImplementerPrompt(
        WorkItem item,
        TriageResult triage,
        IReadOnlyList<string> writablePaths,
        CommandsConfig commands,
        IReadOnlyList<string>? reviewFindings = null,
        ProjectContext? context = null,
        RetryContinuation? retry = null,
        MergeConflicts? conflicts = null,
        SliceStep? slice = null,
        IReadOnlyList<string>? redTests = null,
        IReadOnlyList<string>? blockedPaths = null,
        CheckFailure? checkFailure = null,
        bool fixStep = false,
        IReadOnlyList<AlwaysRunTest>? alwaysRunTests = null)
    {
        var text = new StringBuilder();
        AppendPersonNotes(text, item, reviewer: false);
        if (conflicts is null && slice is not null)
        {
            var current = slice.Plan[slice.Number - 1];
            text.AppendLine($"This work item runs as a plan of {slice.Plan.Count} vertical slices on one branch. Implement {slice.Label} now.");
            text.AppendLine(slice.Number > 1
                ? $"Slices 1 to {slice.Number - 1} are done and committed in this worktree: build on them and do not redo them."
                : "This is the first slice: the tracer bullet through every layer the item touches.");
            text.AppendLine("Do only this slice; later slices come in their own rounds. When you finish, the build and the tests must pass: the harness runs them before the next slice starts. Answer with a self-review of this slice.");
            text.AppendLine("If this slice is too big to finish in one round, do not fail it and do not leave it half done: split it. Finish what already builds and passes, and give `replan` in your answer with the slices that replace this one and every later one (at least two, each a thin end-to-end change). The harness runs the plan you gave.");
            text.AppendLine("If earlier slices already met the goal of this slice and nothing is left to change, do not invent a change: give `alreadyDone` in your answer with the reason and the evidence (file and line in the code). The harness checks the evidence and runs the build and the tests before it counts the slice as done.");
            if (slice.ReplanReason is { Length: > 0 } replanned)
            {
                text.AppendLine($"The round before found this slice too big and split it ({replanned}). What it did so far is in this worktree, not committed yet: keep it if it is right, and finish only this smaller slice.");
            }

            if (current.Description.Length > 0)
            {
                text.AppendLine();
                text.AppendLine(current.Description);
            }

            text.AppendLine();
            text.AppendLine("## Slice plan");
            text.AppendLine();
            for (var i = 0; i < slice.Plan.Count; i++)
            {
                var state = i + 1 < slice.Number ? "done" : i + 1 == slice.Number ? "now" : "later";
                text.AppendLine($"{i + 1}. {slice.Plan[i].Title} ({state})");
            }

            text.AppendLine();
            if (retry is { Interrupted: true, Findings.Count: 0 })
            {
                text.AppendLine($"An earlier run (attempt {retry.Attempt}) was interrupted at this slice; what it did so far is committed here. Check it against the slice and finish it; do not rewrite what works.");
                text.AppendLine();
            }
            else if (retry is not null)
            {
                text.AppendLine($"An earlier attempt (attempt {retry.Attempt}) stopped at this slice; what it did is committed here. Fix exactly the points below and do not rewrite what works.");
                text.AppendLine();
                text.AppendLine("## Findings of the previous attempt");
                text.AppendLine();
                if (retry.Findings.Count == 0)
                {
                    text.AppendLine("- (no findings were recorded; check this slice against the plan)");
                }

                foreach (var finding in retry.Findings)
                {
                    text.AppendLine($"- {finding}");
                }

                text.AppendLine();
            }

            if (reviewFindings is { Count: > 0 })
            {
                text.AppendLine("## Reviewer findings");
                text.AppendLine();
                text.AppendLine("A reviewer asked for changes to the work so far. Fix every finding below as part of this round.");
                text.AppendLine();
                foreach (var finding in reviewFindings)
                {
                    text.AppendLine($"- {finding}");
                }

                text.AppendLine();
            }
        }
        else if (conflicts is not null)
        {
            text.AppendLine($"Your change for this item is committed in this worktree. Other tasks have changed `{conflicts.BaseBranch}` since you started, and a merge of its head into this branch is in progress. It conflicts in the files below.");
            text.AppendLine("Resolve every conflict: keep what the other tasks changed and what your change needs, and remove every conflict marker. Do not abort the merge, do not commit, and change nothing else. Run the build and the tests, then answer with a new self-review of the whole change.");
            if (conflicts.ApprovedHead is { Length: > 0 } approved)
            {
                text.AppendLine($"Your change passed review and the merge gate at commit `{approved}`. That part is approved and stays as it is: only this merge is new, and a reviewer will read only what you change in these files now.");
            }
            text.AppendLine();
            text.AppendLine("## Files with conflicts");
            text.AppendLine();
            foreach (var file in conflicts.Files)
            {
                text.AppendLine($"- `{file}`");
            }

            text.AppendLine();
        }
        else if (retry is { Interrupted: true, Findings.Count: 0 })
        {
            text.AppendLine($"An earlier run (attempt {retry.Attempt}) at this item was interrupted before it finished. What it did so far is committed in this worktree (merged with the current base). Check it against the acceptance criteria and finish it; do not rewrite what works. Then answer with a self-review of the whole change.");
            text.AppendLine();
        }
        else if (retry is not null)
        {
            text.AppendLine(retry.ApprovedHead is { Length: > 0 } approvedHead
                ? $"The change for this item passed review and the merge gate at commit `{approvedHead}`. It is committed in this worktree (merged with the current base), and that part is approved: keep it. Do exactly the points below and nothing else; a reviewer will read only what you change now. Then answer with a new self-review of the whole change."
                : $"An earlier attempt (attempt {retry.Attempt}) at this item was not accepted. Its change is already committed in this worktree (merged with the current base). Continue the existing change: fix exactly the points below and do not rewrite what works. Then answer with a new self-review of the whole change.");
            text.AppendLine();
            text.AppendLine(retry.ApprovedHead is { Length: > 0 } ? "## What is left after the approval" : "## Findings of the previous attempt");
            text.AppendLine();
            if (retry.Findings.Count == 0)
            {
                text.AppendLine("- (no findings were recorded; check the change against the acceptance criteria)");
            }

            foreach (var finding in retry.Findings)
            {
                text.AppendLine($"- {finding}");
            }

            text.AppendLine();
        }
        else if (reviewFindings is { Count: > 0 })
        {
            text.AppendLine("A reviewer asked for changes to your earlier work on this item. Your earlier changes are already committed in this worktree. Fix every finding below, then answer with a new self-review of the whole change.");
            text.AppendLine();
            text.AppendLine("## Reviewer findings");
            text.AppendLine();
            foreach (var finding in reviewFindings)
            {
                text.AppendLine($"- {finding}");
            }

            text.AppendLine();
        }
        else if (checkFailure is not null)
        {
            text.AppendLine("Your earlier work on this item is committed in this worktree, but the harness ran the project's commands on it and one failed. Fix that, then answer with a new self-review of the whole change.");
            text.AppendLine();
        }
        else
        {
            text.AppendLine("Implement this work item.");
            text.AppendLine();
        }

        if (checkFailure is not null)
        {
            text.AppendLine($"## The {checkFailure.Name} command failed");
            text.AppendLine();
            text.AppendLine($"The harness ran the project's {checkFailure.Name} command on your work and it failed. This is its output (the end of it). Fix the cause in the code, not by weakening, skipping or deleting a test. The harness runs the command again when you finish.");
            text.AppendLine();
            text.AppendLine("```");
            text.AppendLine(checkFailure.Output.TrimEnd());
            text.AppendLine("```");
            text.AppendLine();
        }

        AppendWorkItem(text, item, triage.AcceptanceCriteria, triage.AcceptanceTests, triage.DetailedDescription);
        if (HasAcceptanceTests(item, triage))
        {
            text.AppendLine("## Report a status per acceptance test");
            text.AppendLine();
            text.AppendLine("Write an automatic test for each acceptance test you can. In `acceptanceTestResults` give one entry per acceptance test above, with `acceptanceTest` (its text), `status` and `detail`:");
            text.AppendLine("- `passed`: a test covers it and passed in your run. `detail` is the exact name of that test. The reviewer rejects a `passed` whose test does not exist.");
            text.AppendLine("- `failed`: a test covers it and it fails. `detail` is the test name.");
            text.AppendLine("- `manual`: it cannot be automated (special data, an outside system, a manual check). `detail` is the reason; a person verifies it.");
            text.AppendLine("- `not-covered`: you did not address it.");
            text.AppendLine("Never claim `passed` for something you did not test.");
            text.AppendLine();
        }

        if (item.ProofRequested)
        {
            text.AppendLine("## Proof of the change");
            text.AppendLine();
            text.AppendLine("This task changes a page of the local UI, and a person reviews it without running it. Before you edit, take a screenshot of the page, and when you are done take one more of the same page. Use a headless browser if this machine has one (for example headless Edge or Chrome with `--screenshot`, or a Playwright setup the project already has); install nothing. Save the files in the system temp folder and give them in `proof.items` (`beforeImage`, `afterImage`) in your final answer.");
            text.AppendLine("If you cannot take them (no browser, the page needs a login), do not stop and do not block the task: say why in `proof.unavailable`. For a change nobody sees in the page (speed, size, output) give a measured `before` and `after` instead.");
            text.AppendLine();
        }

        AppendWritablePaths(text, writablePaths, "You may create or change files only where one of these glob patterns matches (relative to the worktree root). Never under `.autopilot/`.");
        if (triage.TaskPaths is { Count: > 0 } taskPaths)
        {
            text.AppendLine("## Paths this task allows");
            text.AppendLine();
            text.AppendLine("The task text limits the change. Change files only where one of these glob patterns matches; the merge gate rejects any change outside them, even inside the writable paths above.");
            text.AppendLine();
            foreach (var path in taskPaths)
            {
                text.AppendLine($"- `{path}`");
            }

            text.AppendLine();
        }

        var blocked = (blockedPaths ?? Autopilot.Core.Gate.MergeGate.ProtectedPaths).Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        text.AppendLine("The tool policy blocks only these paths for this run (glob patterns):");
        text.AppendLine();
        foreach (var path in blocked)
        {
            text.AppendLine($"- `{path}`");
        }

        text.AppendLine();
        text.AppendLine("Every other path in the list above may be written, whatever it is: a workflow file, a build file or a config file in the list is yours to change. Do not treat a file as \"only a person may change it\" unless it is blocked here.");
        text.AppendLine();
        text.AppendLine("Write run output (test results, `.trx` files, coverage, logs) to the system temp folder, never into the worktree. Files of those kinds are not committed.");
        text.AppendLine();
        text.AppendLine("## Commands");
        text.AppendLine();
        text.AppendLine($"- Build: `{commands.Build}`");
        text.AppendLine($"- Test: `{commands.Test}`");
        text.AppendLine();
        text.AppendLine(commands.FullTestsInGateOnly
            ? "The build and the tests of your change must pass before you finish. Do not run the whole test suite, even when the item asks for it: it takes longer than one command may run, and the merge gate runs it. Run only your tests, for example `dotnet test <project> --filter FullyQualifiedName~<TestClass>`."
            : "Both must pass before you finish.");
        text.AppendLine();
        var always = (alwaysRunTests ?? []).Where(e => e is not null && !string.IsNullOrWhiteSpace(e.Project)).ToList();
        if (always.Count > 0)
        {
            AlwaysRunCommands.Append(text, always, commands);
        }

        if (redTests is { Count: > 0 })
        {
            AppendRedTests(text, redTests);
        }

        if (fixStep || redTests is { Count: > 0 })
        {
            AppendFixStepRules(text);
        }

        text.Append(context?.Render(AgentRole.Implementer));
        return text.ToString();
    }

    /// <summary>The user prompt of the red-test step: the acceptance criteria, the test paths (the only place it may write) and the commands.</summary>
    public static string RedTestPrompt(WorkItem item, TriageResult triage, IReadOnlyList<string> testPaths, CommandsConfig commands, ProjectContext? context = null)
    {
        var text = new StringBuilder();
        text.AppendLine("Write the failing tests for this work item. Do not implement it.");
        text.AppendLine();
        AppendWorkItem(text, item, triage.AcceptanceCriteria, triage.AcceptanceTests, triage.DetailedDescription);
        text.AppendLine("## Test paths");
        text.AppendLine();
        text.AppendLine("You may create or change files only where one of these glob patterns matches (relative to the worktree root). Every other write is denied and fails the step. Never under `.autopilot/`.");
        text.AppendLine();
        foreach (var path in testPaths)
        {
            text.AppendLine($"- `{path}`");
        }

        text.AppendLine();
        text.AppendLine("## Commands");
        text.AppendLine();
        text.AppendLine($"- Build: `{commands.Build}`");
        text.AppendLine($"- Test: `{commands.Test}`");
        text.AppendLine();
        text.AppendLine("The build must pass. The new tests must fail because the behaviour is missing, not because of a typing or compile error.");
        if (commands.FullTestsInGateOnly)
        {
            text.AppendLine("Do not run the whole test suite: run only the new tests, with `--filter`.");
        }

        text.AppendLine();
        text.Append(context?.Render(AgentRole.RedTest));
        return text.ToString();
    }

    /// <summary>Added to the red-test prompt for the one retry: every new test passed, so none proves the behaviour is missing.</summary>
    public static string RedTestRetryPrompt(string basePrompt, IReadOnlyList<string> testFiles)
    {
        ArgumentNullException.ThrowIfNull(basePrompt);
        ArgumentNullException.ThrowIfNull(testFiles);
        var text = new StringBuilder(basePrompt);
        text.AppendLine();
        text.AppendLine("## Your tests all passed");
        text.AppendLine();
        text.AppendLine("The harness built the project and ran the tests: every new test passed, so none of them proves that the behaviour is missing. Change or add a test so that at least one fails on the current code, with an assertion that the missing behaviour makes fail. Do not write production code. A compile error, a crash or a run with no tests is not a failing test.");
        text.AppendLine();
        foreach (var file in testFiles)
        {
            text.AppendLine($"- `{file}`");
        }

        return text.ToString();
    }

    /// <summary>The section of the implementer prompt for the green step: the red tests are fixed.</summary>
    private static void AppendRedTests(StringBuilder text, IReadOnlyList<string> redTests)
    {
        text.AppendLine("## Red tests are fixed");
        text.AppendLine();
        text.AppendLine("These test files were written first and fail on purpose, so the failing tests are the specification and the production code is what is wrong. Make them pass by changing production code.");
        text.AppendLine("Do not change a red test file, not even to reach the same result another way: a rewritten assertion (parsing the reply differently to compare the same text, a new expected value, a weaker check) counts as a change, and so does deleting a test, adding a skip, or adding code that can keep an assertion from running or failing (an early return, a condition or a catch around it). The harness compares each file with its red version after your run and rejects the whole change when one differs, so no review, gate or pull request follows and the run is lost.");
        text.AppendLine("Only the red tests are fixed: the test methods the red-test step added. Older test methods in the same file (they existed before this task) are not red tests. When the planned change makes one obsolete, update it to the new design; the existing-test rules apply (do not delete it, skip it or weaken it, and name the file in your `doubts`; a changed assertion is held for a person to approve).");
        text.AppendLine("If a test cannot pass without a change to it, stop, leave the file as it is, and say in your `doubts` which test and why; a person decides. The one exception is a compile error or a wrong test setup: fix only that, never with a new return, throw, catch or condition before an assertion, change nothing else in the file, and name the file and the reason in your `doubts`.");
        text.AppendLine();
        foreach (var file in redTests)
        {
            text.AppendLine($"- `{file}`");
        }

    }

    /// <summary>The "Writable paths" section: the sentence for the role, then one glob pattern per line.</summary>
    private static void AppendWritablePaths(StringBuilder text, IReadOnlyList<string> writablePaths, string sentence)
    {
        text.AppendLine("## Writable paths");
        text.AppendLine();
        text.AppendLine(sentence);
        text.AppendLine();
        foreach (var path in writablePaths)
        {
            text.AppendLine($"- `{path}`");
        }

        text.AppendLine();
    }

    /// <summary>The rules of the fix step: they hold whether or not it has red tests.</summary>
    private static void AppendFixStepRules(StringBuilder text)
    {
        text.AppendLine("## Fix step rules");
        text.AppendLine();
        text.AppendLine("- Read the decision records for the area before coding.");
        text.AppendLine("- Build only what the task asks: no flags, fallbacks, migrations or retries added for safety.");
        text.AppendLine("- Do not edit, skip or delete any existing test (not only the red ones) and do not change an assert. The harness compares every existing test file with its version at the base commit and rejects the change, even when build and tests are green.");
        text.AppendLine("- Do not replace the task's check with an easier one.");
        text.AppendLine("- Do not contradict a decision record.");
        text.AppendLine("- Stored data, existing public contracts, secrets or configuration, paid resources and old integrations are reserved: build nothing for them and stop and name the record in `doubts`.");
        text.AppendLine();
    }

    public static string ReviewerPrompt(WorkItem item, TriageResult triage, string diff, ProjectContext? context = null, string depth = "standard",
        IReadOnlyList<Autopilot.Core.Review.ReviewRoundFinding>? earlierFindings = null, string? fixSince = null, IReadOnlyList<string>? writablePaths = null)
    {
        var text = new StringBuilder();
        text.AppendLine(fixSince is null ? "Review this change." : "Review the fix to this change.");
        text.AppendLine();
        if (string.Equals(depth, "deep", StringComparison.OrdinalIgnoreCase))
        {
            text.AppendLine("Review in depth: check edge cases, error handling and every acceptance criterion against the diff.");
            text.AppendLine();
        }

        AppendWorkItem(text, item, triage.AcceptanceCriteria, triage.AcceptanceTests, triage.DetailedDescription);
        if (HasAcceptanceTests(item, triage))
        {
            text.AppendLine("Check the diff against each acceptance test above, one by one. For every acceptance test that the diff does not clearly satisfy or prove with a test, add a finding that names it.");
            text.AppendLine();
            text.AppendLine("Also confirm or correct the status of each acceptance test from the diff and the test run. In `acceptanceTestResults` give one entry per acceptance test, with `acceptanceTest` (its text), `status` (`passed`, `failed`, `manual` or `not-covered`) and `detail` (the test name for passed and failed, the reason for manual). The implementer's statuses may be wrong: a `passed` needs a test that exists in the diff or the repo and that passed; if the named test does not exist, correct it to `not-covered`. A `manual` needs a real reason why it cannot be automated.");
            text.AppendLine();
        }

        if (triage.TaskPaths is { Count: > 0 } taskPaths)
        {
            text.AppendLine($"This task allows changes only in: {string.Join(", ", taskPaths.Select(p => $"`{p}`"))}. A change to any other file breaks the task's own limit: add a finding for it and do not approve.");
            text.AppendLine();
        }

        if (writablePaths is { Count: > 0 })
        {
            AppendWritablePaths(text, writablePaths, "The fix round may create or change files only where one of these glob patterns matches (relative to the worktree root). Never under `.autopilot/`.");
        }

        AppendPersonNotes(text, item, reviewer: true);
        if (earlierFindings is { Count: > 0 })
        {
            text.AppendLine("## Findings of earlier review rounds");
            text.AppendLine();
            text.AppendLine("Earlier rounds raised these findings. Check each against the diff below. In `earlierFindings` give one entry per id with `status`: `fixed`, `still-open` or `withdrawn` (you now think it was not a defect). Do not leave an id out: a missing or unknown status counts as `still-open`. Refer to a finding by its id, and do not list it again as a new finding unless it is still open and you have new evidence for it.");
            text.AppendLine();
            foreach (var earlier in earlierFindings)
            {
                text.AppendLine($"- {earlier.Id}: {earlier.Text}");
            }

            text.AppendLine();
        }

        if (fixSince is not null)
        {
            text.AppendLine("## Fix since the last review round");
            text.AppendLine();
            text.AppendLine($"This is a later review round. The change was reviewed before at commit `{fixSince}`, and the implementer has made a fix since. The diff below is only that fix, not the whole change. Do not review the whole change again from scratch: check that the fix does what each earlier finding asked, and read the new lines for a problem the fix introduced. You may still raise a new finding, but only about the new lines or something the fix broke. The rest of the change is in the working tree if you need context. Rate `win` and `shippingRisk` for the whole change with this fix in it, not for the fix alone.");
            text.AppendLine();
        }

        text.AppendLine(fixSince is null ? "## Diff" : "## Fix diff");
        text.AppendLine();
        var shown = diff.Length > MaxDiffChars
            ? diff[..MaxDiffChars] + "\n... (diff cut here; run `git diff HEAD~1` to see the rest)\n"
            : diff;
        text.AppendLine("```diff");
        text.AppendLine(shown.TrimEnd());
        text.AppendLine("```");
        var rules = context?.Render(AgentRole.Reviewer);
        if (!string.IsNullOrEmpty(rules))
        {
            text.AppendLine();
            text.Append(rules);
        }

        return text.ToString();
    }

    /// <summary>
    /// The reviewer's prompt of a delta attempt (ADR 0056): the change was approved at <paramref name="gatedHead"/> and
    /// passed the gate there; <paramref name="diff"/> is only what changed since, in <paramref name="files"/>.
    /// </summary>
    public static string DeltaReviewerPrompt(
        WorkItem item, TriageResult triage, string diff, string gatedHead, Pipeline.DeltaReason reason, IReadOnlyList<string> files,
        ProjectContext? context = null, string depth = "standard")
    {
        var text = new StringBuilder();
        text.AppendLine("Review the new part of this change.");
        text.AppendLine();
        text.AppendLine($"The change for this work item was reviewed and approved at commit `{gatedHead}`, and it passed the merge gate there. After that, {reason.Sentence}. The diff below is only the new part: what changed since `{gatedHead}` in the files that part touched. The earlier approval stays valid: do not review the approved part again and do not ask for changes to it.");
        text.AppendLine();
        text.AppendLine(reason.Kind == Pipeline.DeltaReason.MergeConflict
            ? "Check that the new part keeps both what the other tasks changed and what this change needs, that it leaves no conflict marker, and that it changes nothing else."
            : "Check that the new part does what the edited text of the work item asks for, and nothing else.");
        if (string.Equals(depth, "deep", StringComparison.OrdinalIgnoreCase))
        {
            text.AppendLine("Review this part in depth: check edge cases and error handling.");
        }

        text.AppendLine("Do not judge the acceptance tests against this diff alone: their statuses stay as the earlier review gave them. Leave `acceptanceTestResults` empty unless this part changes the status of an acceptance test.");
        text.AppendLine();
        AppendWorkItem(text, item, triage.AcceptanceCriteria, triage.AcceptanceTests, triage.DetailedDescription);
        AppendPersonNotes(text, item, reviewer: true);
        text.AppendLine("## Files of the new part");
        text.AppendLine();
        foreach (var file in files)
        {
            text.AppendLine($"- `{file}`");
        }

        text.AppendLine();
        text.AppendLine($"## Diff since `{gatedHead}`");
        text.AppendLine();
        var shown = diff.Length > MaxDiffChars
            ? diff[..MaxDiffChars] + $"\n... (diff cut here; run `git diff {gatedHead} HEAD` on the files above to see the rest)\n"
            : diff;
        text.AppendLine("```diff");
        text.AppendLine(shown.TrimEnd());
        text.AppendLine("```");
        var rules = context?.Render(AgentRole.Reviewer);
        if (!string.IsNullOrEmpty(rules))
        {
            text.AppendLine();
            text.Append(rules);
        }

        return text.ToString();
    }

    /// <summary>The system prompt of the link planner (#823).</summary>
    public static string LinkPlannerSystemPrompt() => ReadResource("link-planner.md");

    public static string LinkPlannerSchema() => ReadResource("link-planner.schema.json");

    /// <summary>
    /// The prompt of the link planner: every open task of the group (id, title, text, declared and triage write paths, the
    /// <c>depends-on</c> ids it has) and the pairs whose paths overlap, which the pool already runs one after the other.
    /// </summary>
    public static string LinkPlannerPrompt(IReadOnlyList<Pool.LinkPlanTask> tasks, IReadOnlyList<(string First, string Second)> overlapping, string? rules = null)
    {
        var text = new StringBuilder();
        text.AppendLine("Propose depends-on links between these open tasks of one group.");
        text.AppendLine();
        foreach (var task in tasks)
        {
            text.AppendLine($"## Task {task.Id}: {task.Title}");
            text.AppendLine();
            text.AppendLine(string.IsNullOrWhiteSpace(task.Body) ? "(no text)" : task.Body.Trim());
            text.AppendLine();
            text.AppendLine("Paths declared in the text: " + (task.DeclaredPaths.Count == 0 ? "(none)" : string.Join(", ", task.DeclaredPaths)));
            text.AppendLine("Write paths from triage: " + (task.TriagePaths.Count == 0 ? "(none)" : string.Join(", ", task.TriagePaths)));
            text.AppendLine("Already depends on: " + (task.DependsOn.Count == 0 ? "(none)" : string.Join(", ", task.DependsOn)));
            text.AppendLine();
        }

        text.AppendLine("## Pairs the pool already runs one after the other (their write paths overlap)");
        text.AppendLine();
        text.AppendLine(overlapping.Count == 0 ? "(none)" : string.Join(Environment.NewLine, overlapping.Select(p => $"- {p.First} and {p.Second}")));
        if (!string.IsNullOrWhiteSpace(rules))
        {
            text.AppendLine();
            text.AppendLine("## Project rules");
            text.AppendLine();
            text.AppendLine(rules);
        }

        return text.ToString();
    }

    /// <summary>The system prompt of the second-opinion reviewer.</summary>
    public static string SecondOpinionSystemPrompt() => ReadResource("second-opinion.md");

    public static string SecondOpinionSchema() => ReadResource("second-opinion.schema.json");

    /// <summary>The prompt of the second opinion: the work item and the diff, nothing from the first review, so the read stays independent.</summary>
    public static string SecondOpinionPrompt(WorkItem item, TriageResult triage, string diff)
    {
        var text = new StringBuilder();
        text.AppendLine("Give a second opinion on this change.");
        text.AppendLine();
        AppendWorkItem(text, item, triage.AcceptanceCriteria, triage.AcceptanceTests, triage.DetailedDescription);
        text.AppendLine("## Diff");
        text.AppendLine();
        var shown = diff.Length > MaxDiffChars
            ? diff[..MaxDiffChars] + "\n... (diff cut here; read the files for the rest)\n"
            : diff;
        text.AppendLine("```diff");
        text.AppendLine(shown.TrimEnd());
        text.AppendLine("```");
        return text.ToString();
    }

    private static bool HasAcceptanceTests(WorkItem item, TriageResult triage) =>
        triage.AcceptanceTests is { Count: > 0 } || Autopilot.Core.Tasks.AcceptanceTestsSection.Parse(item.Body).Items.Count > 0;

    private static void AppendWorkItem(StringBuilder text, WorkItem item, IReadOnlyList<string>? criteria, IReadOnlyList<string>? givenTests = null, TriageDetail? detail = null)
    {
        var parsed = Autopilot.Core.Tasks.AcceptanceTestsSection.Parse(item.Body);
        var tests = givenTests is { Count: > 0 } ? givenTests : parsed.Items;
        var story = parsed.Items.Count > 0 ? parsed.Story : item.Body;
        text.AppendLine($"## Work item {item.Id}: {item.Title}");
        text.AppendLine();
        text.AppendLine(string.IsNullOrWhiteSpace(story) ? "(no description)" : story.Trim());
        text.AppendLine();
        AppendImages(text, item.Images, item.UnreadImages, "## Images of this work item");
        if (item.Labels.Count > 0)
        {
            text.AppendLine($"Labels: {string.Join(", ", item.Labels)}");
            text.AppendLine();
        }

        if (detail is not null)
        {
            text.AppendLine("## Triage's reading of this work item");
            text.AppendLine();
            text.AppendLine("Written by the triage agent from the item and the code, because the item's text is thin. These are not the person's words: where they differ, the item above wins, and an open point is not a requirement.");
            text.AppendLine();
            text.AppendLine(TriageDetailText.Render(detail, TriageDetailText.English));
            text.AppendLine();
        }

        if (tests.Count > 0)
        {
            text.AppendLine("## Acceptance tests");
            text.AppendLine();
            text.AppendLine("Written by a person. They are the first source of \"done\": the change is done when each one holds. Do not reinterpret them; the criteria from triage below come second.");
            text.AppendLine();
            foreach (var test in tests)
            {
                text.AppendLine($"- {test}");
            }

            text.AppendLine();
        }

        if (criteria is not null)
        {
            text.AppendLine("## Acceptance criteria");
            text.AppendLine();
            if (criteria.Count == 0)
            {
                text.AppendLine("(none given)");
            }

            foreach (var criterion in criteria)
            {
                text.AppendLine($"- {criterion}");
            }

            text.AppendLine();
        }
    }

    /// <summary>The rule for the images of a description, above the list of their files.</summary>
    public const string ImageRule =
        "These images are part of the description. Open each file with the Read tool (it shows you the picture) before you decide anything. The files are outside the worktree: only read them, and do not copy them into the repository.";

    private static void AppendImages(StringBuilder text, IReadOnlyList<WorkItemImage>? images, IReadOnlyList<string>? unread, string heading)
    {
        if (images is not { Count: > 0 } && unread is not { Count: > 0 })
        {
            return;
        }

        text.AppendLine(heading);
        text.AppendLine();
        if (images is { Count: > 0 })
        {
            text.AppendLine(ImageRule);
            text.AppendLine();
        }

        AppendImageList(text, images, unread);
        text.AppendLine();
    }

    internal static void AppendImageList(StringBuilder text, IReadOnlyList<WorkItemImage>? images, IReadOnlyList<string>? unread)
    {
        foreach (var image in images ?? [])
        {
            text.AppendLine($"- `{image.Reference}` is the file `{image.Path}`");
        }

        foreach (var address in unread ?? [])
        {
            text.AppendLine($"- `{address}` was not read: it is not an image attachment of the tracker, or it could not be downloaded. Do not guess what it shows.");
        }
    }

    private static string ResourceBase(AgentRole role) => role switch
    {
        AgentRole.Triage => "triage",
        AgentRole.Implementer => "implementer",
        AgentRole.Reviewer => "reviewer",
        AgentRole.RedTest => "red-test",
        AgentRole.Research => "research",
        AgentRole.Spec => "spec",
        AgentRole.ReviewGuide => "review-guide",
        AgentRole.Investigate => "investigate",
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, null),
    };

    private static string ReadResource(string fileName)
    {
        var name = "Autopilot.Core.Prompts." + fileName;
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded resource {name} is missing.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
