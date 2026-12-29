using System.Text;
using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Spec;

namespace Autopilot.Core.Pipeline;

public sealed partial class AutopilotPipeline
{
    /// <summary>The id of the Spec step in a pipeline definition.</summary>
    public const string SpecStepId = "spec";

    /// <summary>
    /// The Spec step, between triage and the implementer. It runs for a UI task that has no mockup (and for a task a person labelled
    /// <c>spec</c>): an agent that may write only <c>docs/design/task-&lt;id&gt;-mockup.html</c> writes the requirements, the UX and UI
    /// requirements, the mockup, and its own decisions. The harness commits the mockup as the first commit of the task's branch and
    /// writes the "## Spec" section into the task. A UI task that still has no mockup after this step does not go on to the implementer.
    /// </summary>
    private sealed class SpecStep(AutopilotPipeline p) : IPipelineStep
    {
        public bool NeedsWorktree => true;

        public async Task<ImplementResult?> RunAsync(StepRun run, PipelineStep definition, CancellationToken ct)
        {
            var id = run.Id;
            var plan = SpecPlan.For(p._config.Spec, run.Item);
            if (!plan.Run && SpecSection.Extract(run.Item.Body) is { } named
                && named.Contains(SpecSection.MockupPath(id), StringComparison.OrdinalIgnoreCase)
                && !File.Exists(Path.Combine(run.Worktree, SpecSection.MockupPath(id).Replace('/', Path.DirectorySeparatorChar))))
            {
                // The Spec names this task's mockup, but the branch of this attempt does not hold it (a clean start from the base
                // drops the first commit of an earlier attempt): take it back from the earlier branches, else draw it again.
                if (await RestoreMockupAsync(run, ct).ConfigureAwait(false))
                {
                    return null;
                }

                p.Write($"{id}: the Spec names {SpecSection.MockupPath(id)} but no earlier branch has it; the Spec step runs again");
                plan = new SpecPlan(true, false, true, null);
            }

            if (!plan.Run)
            {
                p.Write($"{id}: spec skipped: {plan.SkipReason}");
                p.AgentRunRecorder?.Begin(id, Runs.AgentRunRoles.Spec)?.Skip(plan.SkipReason ?? "not needed");
                return null;
            }

            var path = SpecSection.MockupPath(id);
            var file = Path.Combine(run.Worktree, path.Replace('/', Path.DirectorySeparatorChar));
            var writable = plan.IsUi ? new[] { path } : [];
            p.ReportStage(id, Pool.PoolStages.Spec);
            p.Write($"{id}: spec");
            var prompt = SpecPrompt.Build(run.Item, plan.IsUi, path, run.Context);
            SpecContent spec;
            // The agent is rerun at most once, and only when its Write of the mockup was refused.
            for (var attempt = 0; ; attempt++)
            {
                var result = await p.RunAgentAsync(id, AgentRole.Spec, run.Worktree, prompt, writable, ct, Runs.AgentRunRoles.Spec,
                    images: run.Item.Images, postCheck: () => OutsideCheckAsync(run, writable, ct)).ConfigureAwait(false);
                if (!result.Succeeded)
                {
                    return await p.RejectAsync(run.Item, run.Branch, run.RunFolder, ImplementOutcome.Failed, $"The Spec step failed: {result.Error}").ConfigureAwait(false);
                }

                string? refused = null;
                try
                {
                    if (result.StructuredOutput is not { ValueKind: System.Text.Json.JsonValueKind.Object } json)
                    {
                        throw new InvalidOperationException("The Spec step returned no structured output.");
                    }

                    var saysWritten = SpecResult.MockupWritten(json);
                    if ((plan.IsUi || saysWritten) && !File.Exists(file))
                    {
                        // Asked whatever the agent says: one that admits it wrote no mockup gets the same second run.
                        refused = SpecHookLog.RefusedWrite(run.RunFolder);
                        if (refused is not null)
                        {
                            throw new InvalidOperationException($"The Spec step's mockup {path} was not written: its Write was refused ({refused}).");
                        }
                    }

                    spec = SpecResult.Parse(json, plan.IsUi, path, out var written);
                    if (written)
                    {
                        if (!File.Exists(file))
                        {
                            throw new InvalidOperationException($"The Spec step's mockup {path} is not usable: the mockup file does not exist (the agent said it wrote it).");
                        }

                        var problem = SpecMockup.Check(await File.ReadAllTextAsync(file, ct).ConfigureAwait(false));
                        if (problem is not null)
                        {
                            throw new InvalidOperationException($"The Spec step's mockup {path} is not usable: {problem}.");
                        }
                    }

                    break;
                }
                catch (InvalidOperationException ex)
                {
                    if (refused is not null && attempt == 0)
                    {
                        p.Write($"{id}: the Write of the mockup was refused ({refused}); the Spec step runs again once");
                        prompt = SpecPrompt.Build(run.Item, plan.IsUi, path, run.Context, refused);
                        continue;
                    }

                    return await p.RejectAsync(run.Item, run.Branch, run.RunFolder, ImplementOutcome.Failed, ex.Message).ConfigureAwait(false);
                }
            }

            // The mockup is the first commit of the branch, before any test or code.
            var message = CommitMessages.Mockup(p._config.CommitStyle, run.Item);
            if (spec.Mockup is not null)
            {
                await p._git.CommitAllAsync(run.Worktree, message, ct).ConfigureAwait(false);
            }

            var body = SpecSection.Write(run.Item.Body, spec);
            run.Item = run.Item with { Body = body };
            if (p.Options.SaveSpec is { } save)
            {
                try
                {
                    await save(id, spec, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The Spec still reaches this run through the item; only the stored task text missed it.
                    p.Write($"{id}: the Spec could not be written into the task: {ex.Message}");
                }
            }

            return null;
        }

        private async Task<bool> RestoreMockupAsync(StepRun run, CancellationToken ct)
        {
            var path = SpecSection.MockupPath(run.Id);
            var candidates = new List<string>();
            for (var n = 1; await p._git.BranchExistsAsync($"{run.Branch}-attempt-{n}", ct).ConfigureAwait(false); n++)
            {
                candidates.Insert(0, $"{run.Branch}-attempt-{n}");
            }

            candidates.Add(run.Branch);
            foreach (var branch in candidates)
            {
                string html;
                try
                {
                    var commit = await p._git.TryGetCommitAsync(branch, ct).ConfigureAwait(false);
                    if (commit is null)
                    {
                        continue;
                    }

                    html = await p._git.ReadFileAtAsync(commit, path, ct).ConfigureAwait(false);
                }
                catch (GitException)
                {
                    continue;
                }

                if (SpecMockup.Check(html) is not null)
                {
                    continue;
                }

                var file = Path.Combine(run.Worktree, path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                await File.WriteAllTextAsync(file, html, ct).ConfigureAwait(false);
                await p._git.CommitAllAsync(run.Worktree, CommitMessages.Mockup(p._config.CommitStyle, run.Item), ct).ConfigureAwait(false);
                p.Write($"{run.Id}: the mockup {path} was taken back from {branch}");
                return true;
            }

            return false;
        }

        // The Spec agent may write only the mockup file; anything else it changed is put back and fails the step.
        private async Task<string?> OutsideCheckAsync(StepRun run, IReadOnlyList<string> writable, CancellationToken ct)
        {
            var changed = await ChangedFilesAsync(run.Worktree, ct).ConfigureAwait(false);
            var outside = changed.Where(f => !writable.Contains(f.Replace((char)92, '/'), StringComparer.OrdinalIgnoreCase)).ToList();
            if (outside.Count == 0)
            {
                return null;
            }

            await RevertFilesAsync(run.Worktree, outside, ct).ConfigureAwait(false);
            return $"The Spec step wrote outside its mockup file: {string.Join(", ", outside)}. It may write only the mockup. Those files were reverted.";
        }
    }
}
