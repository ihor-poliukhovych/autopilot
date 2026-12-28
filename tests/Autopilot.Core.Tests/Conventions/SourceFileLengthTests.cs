namespace Autopilot.Core.Tests.Conventions;

/// <summary>
/// A .cs, .js or .css file under src/ stays within <see cref="Limit"/> lines. The files in <see cref="Exceptions"/> are
/// over it today; remove each from the list in the pull request that divides it, and never add one.
/// <see cref="SourceFileSizeTests"/> keeps its own, higher ceiling for every .cs file.
/// </summary>
[Trait("Category", "Convention")]
public sealed class SourceFileLengthTests
{
    private const int Limit = 400;

    private static readonly string[] Exceptions =
    [
        "src/Autopilot.AzureDevOps/AzureDevOpsClient.cs",
        "src/Autopilot.AzureDevOps/AzureDevOpsSettings.cs",
        "src/Autopilot.ClaudeCode/ClaudeAuth.cs",
        "src/Autopilot.ClaudeCode/ClaudeCodeRunner.cs",
        "src/Autopilot.Cli/Commands/BackendCommands.cs",
        "src/Autopilot.Cli/Commands/DoctorCommand.cs",
        "src/Autopilot.Cli/Commands/PipelineCommands.cs",
        "src/Autopilot.Cli/Commands/PoolUnattendedCommands.cs",
        "src/Autopilot.Cli/Commands/ProjectCommand.cs",
        "src/Autopilot.Cli/Commands/PromptScheduleCommands.cs",
        "src/Autopilot.Cli/Commands/TaskCommand.cs",
        "src/Autopilot.Cli/ProjectServices.cs",
        "src/Autopilot.Core/Analysis/ProjectAnalyzer.cs",
        "src/Autopilot.Core/Analysis/StackDetector.cs",
        "src/Autopilot.Core/Config/AutopilotConfig.cs",
        "src/Autopilot.Core/Config/SyncConfig.cs",
        "src/Autopilot.Core/Contracts.cs",
        "src/Autopilot.Core/Evals/EvalRunner.cs",
        "src/Autopilot.Core/Facts/GateFactsCollector.cs",
        "src/Autopilot.Core/Facts/TestReportCounts.cs",
        "src/Autopilot.Core/Gate/GateScopeSelector.cs",
        "src/Autopilot.Core/Gate/MergeGate.cs",
        "src/Autopilot.Core/Git/GitClient.cs",
        "src/Autopilot.Core/Intake/HttpTaskSourceSync.cs",
        "src/Autopilot.Core/Knowledge/KbProposalApplier.cs",
        "src/Autopilot.Core/Knowledge/KbUpdateBranch.cs",
        "src/Autopilot.Core/Pipeline/AssertionStatements.cs",
        "src/Autopilot.Core/Pipeline/AutopilotPipeline.Implement.cs",
        "src/Autopilot.Core/Pipeline/AutopilotPipeline.Slices.cs",
        "src/Autopilot.Core/Pipeline/AutopilotPipeline.Steps.cs",
        "src/Autopilot.Core/Pipeline/AutopilotPipeline.Triage.cs",
        "src/Autopilot.Core/Pipeline/AutopilotPipeline.Worktree.cs",
        "src/Autopilot.Core/Pipeline/AutopilotPipeline.cs",
        "src/Autopilot.Core/Pipeline/RedTestGuard.cs",
        "src/Autopilot.Core/Policy/ToolPolicyEvaluator.cs",
        "src/Autopilot.Core/Pool/IntegrationService.cs",
        "src/Autopilot.Core/Pool/ParkCodes.cs",
        "src/Autopilot.Core/Pool/ParkEvidenceCollector.cs",
        "src/Autopilot.Core/Pool/PipelinePoolTasks.cs",
        "src/Autopilot.Core/Pool/PoolMaster.cs",
        "src/Autopilot.Core/Pool/PoolMasterReview.cs",
        "src/Autopilot.Core/Pool/PoolParkedRecheck.cs",
        "src/Autopilot.Core/Pool/PoolRunner.Context.Scheduling.cs",
        "src/Autopilot.Core/Pool/PoolRunner.Context.cs",
        "src/Autopilot.Core/Pool/PoolSelfCheck.cs",
        "src/Autopilot.Core/Pool/PoolStateStore.cs",
        "src/Autopilot.Core/Pool/PoolTasks.cs",
        "src/Autopilot.Core/Pool/TaskBudget.cs",
        "src/Autopilot.Core/Process/ProcessContainment.cs",
        "src/Autopilot.Core/Prompts/OutputParser.cs",
        "src/Autopilot.Core/Prompts/PromptLibrary.cs",
        "src/Autopilot.Core/PullRequests/GitHubPublisher.cs",
        "src/Autopilot.Core/Runs/AgentRunStore.cs",
        "src/Autopilot.Core/Scheduling/ClaudeAppImport.cs",
        "src/Autopilot.Core/Scheduling/PromptSchedules.cs",
        "src/Autopilot.Core/Scheduling/ScheduleService.cs",
        "src/Autopilot.Core/SelfUpdate/PoolSelfUpdater.cs",
        "src/Autopilot.Core/Sync/TrackerWriteBackService.cs",
        "src/Autopilot.Core/Tasks/LocalTaskService.cs",
        "src/Autopilot.Core/Tasks/MergedTaskCloser.cs",
        "src/Autopilot.Core/Updates/PoolUpdateCoordinator.cs",
        "src/Autopilot.Core/Updates/UpdateService.cs",
        "src/Autopilot.Core/Workspace/Workspace.cs",
        "src/Autopilot.Core/Workspace/WorkspaceHistory.cs",
        "src/Autopilot.Web/PipelineLiveSteps.cs",
        "src/Autopilot.Web/PipelineSteps.cs",
        "src/Autopilot.Web/PoolOperations.Status.cs",
        "src/Autopilot.Web/PoolViews.cs",
        "src/Autopilot.Web/ScheduleOperations.cs",
        "src/Autopilot.Web/SetupService.cs",
        "src/Autopilot.Web/TaskOperations.Inbox.cs",
        "src/Autopilot.Web/TaskOperations.cs",
        "src/Autopilot.Web/wwwroot/app.css",
        "src/Autopilot.Web/wwwroot/js/inbox.js",
        "src/Autopilot.Web/wwwroot/js/nextbar.js",
        "src/Autopilot.Web/wwwroot/js/pipeline.js",
        "src/Autopilot.Web/wwwroot/js/pool.js",
        "src/Autopilot.Web/wwwroot/js/poolstatus.js",
        "src/Autopilot.Web/wwwroot/js/settings.js",
        "src/Autopilot.Web/wwwroot/js/setupform.js",
        "src/Autopilot.Web/wwwroot/js/tasks.js",
        "src/Autopilot.Web/wwwroot/js/wizard.js",
    ];

    [Fact]
    public void No_source_file_is_over_400_lines_except_the_listed_ones()
    {
        var root = RepositoryRoot();

        var message = Unlisted(root, Exceptions);

        Assert.True(message is null, message);
    }

    [Fact]
    public void Every_listed_exception_still_exists_and_is_still_over_400_lines()
    {
        var message = Stale(RepositoryRoot(), Exceptions);

        Assert.True(message is null, message);
    }

    [Fact]
    public void An_unlisted_file_of_401_lines_fails_and_the_message_names_it()
    {
        using var temp = new TempRoot();
        temp.Write("src/Lib/Long.cs", 401);
        temp.Write("src/Lib/Fine.js", 400);
        temp.Write("src/Lib/bin/Skipped.cs", 900);

        var message = Unlisted(temp.Path, []);

        Assert.NotNull(message);
        Assert.Contains("src/Lib/Long.cs: 401 lines", message);
        Assert.DoesNotContain("Fine.js", message);
        Assert.DoesNotContain("Skipped.cs", message);
        Assert.Null(Unlisted(temp.Path, ["src/Lib/Long.cs"]));
    }

    [Fact]
    public void A_listed_file_that_is_gone_or_within_400_lines_fails_and_the_message_names_it()
    {
        using var temp = new TempRoot();
        temp.Write("src/Lib/Short.css", 400);
        temp.Write("src/Lib/Long.js", 401);

        var message = Stale(temp.Path, ["src/Lib/Short.css", "src/Lib/Gone.cs", "src/Lib/Long.js"]);

        Assert.NotNull(message);
        Assert.Contains("src/Lib/Short.css", message);
        Assert.Contains("src/Lib/Gone.cs", message);
        Assert.DoesNotContain("Long.js", message);
    }

    private static string? Unlisted(string root, string[] exceptions)
    {
        var over = SourceFiles(root)
            .Select(f => (Path: System.IO.Path.GetRelativePath(root, f).Replace('\\', '/'), Lines: File.ReadLines(f).Count()))
            .Where(f => f.Lines > Limit && !exceptions.Contains(f.Path, StringComparer.Ordinal))
            .Select(f => $"{f.Path}: {f.Lines} lines")
            .ToList();

        return over.Count == 0
            ? null
            : $"These files are over {Limit} lines; divide each by subject into units with their own names, do not add it to the list:\n" + string.Join('\n', over);
    }

    private static string? Stale(string root, string[] exceptions)
    {
        var stale = exceptions
            .Where(e => !File.Exists(Path.Combine(root, e)) || File.ReadLines(Path.Combine(root, e)).Count() <= Limit)
            .ToList();

        return stale.Count == 0
            ? null
            : "Remove these from the exception list, they are gone or within the limit now:\n" + string.Join('\n', stale);
    }

    private static IEnumerable<string> SourceFiles(string root) =>
        new[] { "*.cs", "*.js", "*.css" }
            .SelectMany(pattern => Directory.EnumerateFiles(Path.Combine(root, "src"), pattern, SearchOption.AllDirectories))
            .Where(f => !Path.GetRelativePath(root, f).Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj"))
            .Order(StringComparer.Ordinal);

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (folder.EnumerateFiles("*.sln").Any() || folder.EnumerateFiles("*.slnx").Any())
            {
                return folder.FullName;
            }
        }

        throw new InvalidOperationException("No solution file above " + AppContext.BaseDirectory);
    }

    private sealed class TempRoot : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "autopilot-length-" + Guid.NewGuid().ToString("N"));

        public void Write(string relative, int lines)
        {
            var file = System.IO.Path.Combine(Path, relative);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
            File.WriteAllLines(file, Enumerable.Repeat("x", lines));
        }

        public void Dispose() => Directory.Delete(Path, true);
    }
}
