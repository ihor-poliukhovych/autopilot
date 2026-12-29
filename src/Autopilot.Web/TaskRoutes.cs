using Autopilot.Core.Onboarding;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>The routes of the tasks of one project.</summary>
internal static class TaskRoutes
{
    public static void Map(RouteGroupBuilder project)
    {
        // ----- tasks -----
        var tasks = project.MapGroup("/tasks");
        tasks.MapGet("/", (string key, string? state, string? q, int? page, int? pageSize, string? release, ProjectScopes p, TaskOperations t, CancellationToken ct) =>
            t.ListAsync(p.Get(key), ct, new TaskQuery(state, q, page ?? 1, pageSize, release)));
        tasks.MapPost("/", (string key, TaskBody b, ProjectScopes p, TaskOperations t, CancellationToken ct) =>
            t.AddAsync(p.Get(key), b.Title ?? string.Empty, b.Body, b.Labels, ct));
        tasks.MapGet("/tree", (string key, string? release, ProjectScopes p, TaskOperations t, CancellationToken ct) => t.TreeAsync(p.Get(key), ct, release));
        tasks.MapGet("/grouping", (string key, ProjectScopes p, TaskOperations t) => t.GroupPreview(p.Get(key)));
        tasks.MapPost("/grouping", (string key, GroupingBody b, ProjectScopes p, TaskOperations t) => t.GroupApply(p.Get(key), b.Groups ?? []));
        tasks.MapPost("/grouping/undo", (string key, ProjectScopes p, TaskOperations t) => t.GroupUndo(p.Get(key)));
        tasks.MapPost("/{number:int}/parent", (string key, int number, ParentBody b, ProjectScopes p, TaskOperations t) =>
            t.SetParent(p.Get(key), number, b.ParentId));
        tasks.MapGet("/{number:int}", (string key, int number, ProjectScopes p, TaskOperations t, CancellationToken ct) => t.DetailAsync(p.Get(key), number, ct));
        tasks.MapPut("/{number:int}", async (string key, int number, TaskBody b, ProjectScopes p, TaskOperations t, CancellationToken ct) =>
        {
            try
            {
                t.Save(p.Get(key), number, b);
            }
            catch (Autopilot.Core.Tasks.TaskVersionConflictException e)
            {
                var reason = $"The task changed since you loaded it: {e.Message}.";
                return Results.Json(new { error = reason, problems = new[] { reason }, version = e.CurrentVersion, reason = e.Message }, statusCode: 409);
            }

            return Results.Ok(await t.DetailAsync(p.Get(key), number, ct));
        });
        tasks.MapPost("/{number:int}/comments", (string key, int number, TextBody b, ProjectScopes p, TaskOperations t) =>
            t.Comment(p.Get(key), number, b.Text ?? string.Empty));
        tasks.MapPost("/{number:int}/close", async (string key, int number, ProjectScopes p, TaskOperations t, MergedTaskOperations m, CancellationToken ct) =>
        {
            var scope = p.Get(key);
            if (await m.CloseTaskAsync(scope, number, ct).ConfigureAwait(false) is not { } changed)
            {
                return new { changed = t.SetClosed(scope, number, true) };
            }

            // A closed task leaves the pool too, so its Inbox card does not come back (D-069).
            scope.Pool.Remove(number.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return new { changed };
        });
        tasks.MapPost("/{number:int}/reopen", (string key, int number, ProjectScopes p, TaskOperations t) => new { changed = t.SetClosed(p.Get(key), number, false) });
        tasks.MapGet("/{id}/card", (string key, string id, ProjectScopes p, TaskOperations t, CancellationToken ct) => t.CardAsync(p.Get(key), id, ct));
        tasks.MapGet("/{id}/steps", StepsAsync);
        project.MapGet("/mcp-icons/{server}", McpIcon);
        tasks.MapPost("/{id}/check-again", async (string key, string id, VerifyBody b, ProjectScopes p, TaskOperations t, CancellationToken ct) =>
            await t.CheckAgainAsync(p.Get(key), id, b.Stage, ct).ConfigureAwait(false));
        tasks.MapPost("/{id}/verify", async (string key, string id, VerifyBody b, ProjectScopes p, TaskOperations t, CancellationToken ct) =>
            new { labels = await t.VerifyAsync(p.Get(key), id, b.Stage, ct).ConfigureAwait(false) });
        tasks.MapPost("/{id}/start", (string key, string id, TaskStartBody? b, ProjectScopes p, TaskOperations t) => t.Start(p.Get(key), id, b?.NoPublish is true));
        tasks.MapPost("/{id}/triage", (string key, string id, ProjectScopes p, TaskOperations t) =>
            Results.Accepted(null, t.StartTriage(p.Get(key), id)));
        tasks.MapPost("/{id}/investigate", (string key, string id, ProjectScopes p, TaskOperations t) =>
            Results.Accepted(null, t.StartInvestigate(p.Get(key), id)));
        tasks.MapPost("/{number:int}/answer", async (string key, int number, AnswerBody b, ProjectScopes p, TaskOperations t, CancellationToken ct) =>
        {
            await TaskOperations.ApplyLinkTrustAsync(p.Get(key), number, b.Option, b.Text, b.Host, ct);
            t.Answer(p.Get(key), number, b.Text ?? string.Empty);
            return await t.DetailAsync(p.Get(key), number, ct);
        });
        tasks.MapPost("/{number:int}/answer-and-continue", (string key, int number, AnswerBody b, ProjectScopes p, TaskOperations t, CancellationToken ct) =>
            t.AnswerAndContinueAsync(p.Get(key), number, b.Text ?? string.Empty, ct, b.Option, b.PostToTracker == true, b.Host));
        project.MapGet("/needs-human", (string key, ProjectScopes p, TaskOperations t, CancellationToken ct) => t.NeedsHumanAsync(p.Get(key), ct));
    }

    private static async Task<PipelineRunSteps> StepsAsync(string key, string id, ProjectScopes p, TaskOperations t, CancellationToken ct)
    {
        var scope = p.Get(key);
        var poolState = new Autopilot.Core.Pool.PoolStateStore(scope.Workspace, scope.Project.Key);
        // A running slot a dead pool left behind is not running (ADR 0202).
        var slot = TaskOperations.PoolAlive(scope, poolState)
            ? poolState.Slots().FirstOrDefault(s => s.WorkItemId == id && s.State == "running") : null;
        var runsLog = Autopilot.Core.Local.ProjectPaths.IsValidId(id)
            ? Path.Combine(Autopilot.Core.Local.ProjectPaths.RunFolder(scope.Project.RepositoryFolder, id, scope.DataFolder), "runs.jsonl")
            : null;
        var runFolder = Autopilot.Core.Local.ProjectPaths.IsValidId(id)
            ? Autopilot.Core.Local.ProjectPaths.RunFolder(scope.Project.RepositoryFolder, id, scope.DataFolder)
            : null;
        // The draft pull request of the task's last run and its status on the tracker: read before the card, so a merge a
        // person made there is recorded and the card reads it. A tracker that cannot be read leaves the status unknown.
        var lastRun = scope.Runs.List(id, 1).FirstOrDefault();
        string? draftStatus = null;
        try
        {
            draftStatus = await DraftMerges.StatusAsync(scope, lastRun, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // An unreadable tracker leaves the status unknown; the page still opens.
        }

        // The card's dots lay over the chips; a tracker that cannot be read leaves the chips as they are.
        PipelineCard? card = null;
        try
        {
            card = await t.FindCardAsync(scope, id, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Without the card the chips keep their stored state, as the comment above says.
        }

        // A local task that the deployed check labelled shows its Verify chips with the commit and time (ADR 0169); other tasks are unchanged.
        var detail = scope.Project.TaskSource == ProjectRegistry.LocalSource && int.TryParse(id, out var number)
            ? (scope.LocalTasks ?? new Autopilot.Core.Tasks.LocalTaskService(scope.Workspace, scope.Project.Key)).Show(number) : null;
        var deployed = detail is not null && detail.Task.Labels.Any(l => l.StartsWith(Autopilot.Core.Tasks.DeployedCheck.LabelPrefix, StringComparison.OrdinalIgnoreCase)) ? detail : null;
        var taskRun = TaskOperations.RunViews(scope, [id]).GetValueOrDefault(id);
        var steps = PipelineRunView.For(scope.AgentRuns, id, slot, runsLog, runFolder,
            new Autopilot.Core.Pool.PoolStateStore(scope.Workspace, scope.Project.Key).CurrentPause(),
            PipelineShape.Of(scope.Settings.Read().Config).ForTask(scope.AgentRuns.ForTask(id).Select(r => r.Role)),
            new Autopilot.Core.Pool.PoolRunEventStore(scope.Workspace, scope.Project.Key).TaskIds().Contains(id, StringComparer.Ordinal),
            scope.AgentRuns.ForTask(id).Any(r => r.Role == Autopilot.Core.Runs.AgentRunRoles.Spec && !r.Skipped),
            deployed?.Task.Labels, deployed?.History,
            card?.Dots.FirstOrDefault(d => d.Id == Autopilot.Core.Pipeline.PipelineDisplaySteps.Verify)?.State == DotState.Current, taskRun) with
        {
            Questions = TaskQuestions.For(scope, id),
            Regressions = new Autopilot.Core.Runs.RegressionStore(scope.Workspace, scope.Project.Key).CountFor(id),
        };
        steps = steps with { Stages = PipelineLiveSteps.WithDraftPullRequest(steps.Stages, lastRun?.PullRequest, draftStatus, scope.Settings.Read().Config.Publisher.Draft) };
        if (lastRun is { Branch: { Length: > 0 } draftBranch } && Autopilot.Core.PullRequests.DraftPublishing.IsLocalDraft(lastRun))
        {
            steps = steps with { Stages = PipelineLiveSteps.WithLocalDraft(steps.Stages, draftBranch) };
        }

        steps = card is null ? steps : steps with { Stages = PipelineSteps.WithStoppedDots(PipelineSteps.WithDots(steps.Stages, card.Dots), card.Dots) };
        // The icons of the project MCP servers a step called, from the hook log of its run folder (ADR 0283).
        var withFailures = t.WithVerifyFailures(scope, id, steps.Stages);
        return steps with { Stages = PipelineMcp.Apply(withFailures, scope.AgentRuns.ForTask(id), runFolder, id, scope.Settings.Read().Config.Mcp, scope.Project.Key) };
    }

    /// <summary>
    /// The icon file of the <c>icon</c> setting of one <c>mcp</c> entry, and nothing else: any other name, a missing file or a path that leaves
    /// the config folder is 404 (ADR 0283).
    /// </summary>
    private static IResult McpIcon(string key, string server, ProjectScopes p)
    {
        var scope = p.Get(key);
        var icon = scope.Settings.Read().Config.Mcp?.FirstOrDefault(e => e.Server == server)?.Icon;
        if (icon is null || Autopilot.Core.Config.ConfigLoader.McpIconProblem(icon) is not null)
        {
            return Results.NotFound();
        }

        var folder = Path.GetFullPath(scope.DataFolder ?? Path.Combine(scope.Project.RepositoryFolder, Autopilot.Core.Config.AutopilotConfig.FolderName));
        var file = Path.GetFullPath(Path.Combine(folder, icon));
        var info = new FileInfo(file);
        if (!file.StartsWith(folder.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || !info.Exists || info.LinkTarget is not null)
        {
            return Results.NotFound();
        }

        var type = Path.GetExtension(file).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            _ => "image/svg+xml",
        };
        return Results.File(File.ReadAllBytes(file), type);
    }
}
