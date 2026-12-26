using System.Text.RegularExpressions;

namespace Autopilot.Core.Tests.Conventions;

/// <summary>
/// Time is read from a <c>TimeProvider</c> (<c>TimeProvider.System</c> where a class has none), so a test can set it.
/// A direct <c>DateTime.UtcNow</c>, <c>DateTimeOffset.UtcNow</c>, <c>DateTime.Now</c> or <c>DateTimeOffset.Now</c> in a file
/// under src/ fails here and names the file. The files in <see cref="Files"/> are left out, each with its reason; the list
/// only shrinks: a listed file that no longer reads the clock directly fails the second test until it is removed.
/// <see cref="Patterns"/> are folders and names that stay out on purpose.
/// </summary>
[Trait("Category", "Convention")]
public sealed partial class ClockConventionTests
{
    private const string NotYet = "Not migrated yet; a later slice of #1232 moves it to TimeProvider.";

    private static readonly Dictionary<string, string> Patterns = new(StringComparer.Ordinal)
    {
        ["src/Autopilot.Core/Gate/"] = "The merge gate is not changed by this clean-up (prefix).",
        ["PromptLibrary.cs"] = "Builds prompts; a person reviews every change to it (ADR 0252).",
        ["Auth"] = "Sign-in code (*Auth*.cs); it is not changed by this clean-up.",
    };

    private static readonly Dictionary<string, string> Files = BuildFiles();

    private static Dictionary<string, string> BuildFiles()
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["src/Autopilot.ClaudeCode/FinalAnswerFile.cs"] = "Compares the clock with a file's last write time, so it keeps the real clock.",
        };

        foreach (var file in new[]
        {
            "src/Autopilot.Core/Evals/EvalRunner.cs",
            "src/Autopilot.Core/Facts/GateFactsCollector.cs",
            "src/Autopilot.Core/Investigate/InvestigationStore.cs",
            "src/Autopilot.Core/Jobs/JobLogWriter.cs",
            "src/Autopilot.Core/Jobs/JobService.cs",
            "src/Autopilot.Core/Knowledge/KbAsk.cs",
            "src/Autopilot.Core/Knowledge/KbProposalStore.cs",
            "src/Autopilot.Core/Local/TriageStore.cs",
            "src/Autopilot.Core/Net/TrustedSiteStore.cs",
            "src/Autopilot.Core/Onboarding/ProjectAutoSetupRunner.cs",
            "src/Autopilot.Core/Pipeline/AutopilotPipeline.Steps.cs",
            "src/Autopilot.Core/Pipeline/AutopilotPipeline.cs",
            "src/Autopilot.Core/Pool/IntegrationService.cs",
            "src/Autopilot.Core/Pool/LinkPlanStore.cs",
            "src/Autopilot.Core/Pool/ParkEvidenceCollector.cs",
            "src/Autopilot.Core/Pool/ParkedEndings.cs",
            "src/Autopilot.Core/Pool/PoolMaster.cs",
            "src/Autopilot.Core/Pool/PoolMasterReview.cs",
            "src/Autopilot.Core/Pool/PoolService.cs",
            "src/Autopilot.Core/Pool/PoolStateStore.cs",
            "src/Autopilot.Core/Pool/PoolWatchdog.cs",
            "src/Autopilot.Core/Pool/PublishedBranchUpdater.cs",
            "src/Autopilot.Core/Pool/PushedHeadStore.cs",
            "src/Autopilot.Core/PullRequests/GitHubPublisher.cs",
            "src/Autopilot.Core/Research/ResearchRunner.cs",
            "src/Autopilot.Core/Roles/ClaudeKnowledgeKeeper.cs",
            "src/Autopilot.Core/Runs/AgentRunStore.cs",
            "src/Autopilot.Core/Runs/RegressionStore.cs",
            "src/Autopilot.Core/Runs/RunStore.cs",
            "src/Autopilot.Core/Runs/SettingsChangeStore.cs",
            "src/Autopilot.Core/Scheduling/ScheduleService.cs",
            "src/Autopilot.Web/CloneJobs.cs",
            "src/Autopilot.Web/DecisionRecords.cs",
            "src/Autopilot.Web/DiffLineOperations.cs",
            "src/Autopilot.Web/DraftMerges.cs",
            "src/Autopilot.Web/Endpoints.cs",
            "src/Autopilot.Web/HttpIntakeOperations.cs",
            "src/Autopilot.Web/KbOperations.cs",
            "src/Autopilot.Web/OnboardingOperations.cs",
            "src/Autopilot.Web/OverviewOperations.cs",
            "src/Autopilot.Web/PoolOperations.Status.cs",
            "src/Autopilot.Web/PoolOperations.cs",
            "src/Autopilot.Web/SessionGuard.cs",
            "src/Autopilot.Web/SetupService.cs",
            "src/Autopilot.Web/TaskOperations.Inbox.cs",
            "src/Autopilot.Web/TaskOperations.cs",
            "src/Autopilot.Web/Updates.cs",
            "src/Autopilot.Web/WorkItemCache.cs",
        })
        {
            files[file] = NotYet;
        }

        return files;
    }

    [GeneratedRegex(@"\bDateTime(?:Offset)?\s*\.\s*(?:Utc)?Now\b")]
    private static partial Regex DirectClock();

    [Fact]
    public void No_file_reads_the_clock_directly_except_the_listed_ones()
    {
        var root = RepositoryRoot();
        var offenders = SourceFiles(root)
            .Where(f => !Files.ContainsKey(f.Relative) && !IsPattern(f.Relative) && ReadsClock(f.Full))
            .Select(f => f.Relative)
            .ToList();

        Assert.True(offenders.Count == 0,
            "These files read DateTime.UtcNow, DateTimeOffset.UtcNow, DateTime.Now or DateTimeOffset.Now directly; use "
            + "TimeProvider (GetUtcNow, GetLocalNow) or TimeProvider.System instead:\n" + string.Join('\n', offenders));
    }

    [Fact]
    public void Every_listed_exception_still_reads_the_clock_directly_and_has_a_reason()
    {
        var root = RepositoryRoot();
        var stale = Files
            .Where(e => string.IsNullOrWhiteSpace(e.Value)
                || !File.Exists(Path.Combine(root, e.Key))
                || !ReadsClock(Path.Combine(root, e.Key)))
            .Select(e => e.Key)
            .ToList();
        stale.AddRange(Patterns.Where(p => string.IsNullOrWhiteSpace(p.Value)).Select(p => p.Key));

        Assert.True(stale.Count == 0, "Remove these from the exception list, they no longer read the clock directly:\n" + string.Join('\n', stale));
    }

    private static bool IsPattern(string relative)
    {
        var name = relative[(relative.LastIndexOf('/') + 1)..];
        return relative.StartsWith("src/Autopilot.Core/Gate/", StringComparison.Ordinal)
            || name == "PromptLibrary.cs"
            || (name.Contains("Auth", StringComparison.Ordinal) && name.EndsWith(".cs", StringComparison.Ordinal));
    }

    private static bool ReadsClock(string file) =>
        File.ReadLines(file).Any(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal) && DirectClock().IsMatch(line));

    private static IEnumerable<(string Full, string Relative)> SourceFiles(string root) =>
        Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Select(f => (Full: f, Relative: Path.GetRelativePath(root, f).Replace('\\', '/')))
            .Where(f => !f.Relative.Split('/').Any(p => p is "bin" or "obj"));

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
}
