using System.Globalization;
using System.Text;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Prompts;

namespace Autopilot.Core.Research;

/// <summary>A follow-up task the research agent suggests. A person accepts or drops it; it never starts by itself.</summary>
/// <summary>A follow-up task the research agent suggests, with the acceptance tests that make it a task of its own.</summary>
public sealed record ResearchProposal(string Title, string Description, IReadOnlyList<string> AcceptanceTests);

/// <summary>What a research run produced: the report file, what the agent could not read, and its follow-up proposals.</summary>
public sealed record ResearchResult(string ReportPath, IReadOnlyList<string> UnreadSources, IReadOnlyList<ResearchProposal> Proposals);

/// <summary>
/// Runs the research agent for one task. The agent has the web tools and read-only repository tools and no way to write;
/// its answer is the report, and this class stores it as <c>&lt;research folder&gt;/&lt;task number&gt;.md</c>. That file is the only thing
/// a research run writes.
/// With a pool's integration branch the agent reads that branch in its own detached worktree, the same way the pool master
/// does, so it never sees files that exist only in the project folder (untracked drafts, other work in progress).
/// </summary>
public sealed class ResearchRunner(IAgentRunner runner, string workingDirectory, string researchFolder, string runFolder, RoleConfig? role = null,
    Git.GitClient? git = null, Func<string?>? integrationBranch = null, string? worktreeRoot = null,
    IApprovedResearchFolders? approvedFolders = null, AutopilotConfig? config = null)
{
    public const string WorktreeNamePrefix = "@research-";

    public async Task<ResearchResult> RunAsync(string taskNumber, string title, string body, CancellationToken cancellationToken = default)
    {
        if (taskNumber.Length == 0 || !taskNumber.All(char.IsAsciiDigit))
        {
            throw new ArgumentException("A task number has digits only.", nameof(taskNumber));
        }

        // ADR 0117: a private folder the task names is read only when a person approved it; otherwise the run fails here, before it starts.
        var readable = ReadableFolders(title + " " + body);

        var folder = Path.Combine(runFolder, $"{TimeProvider.System.GetUtcNow().UtcDateTime:yyyyMMdd-HHmmss}-{taskNumber}-research");
        Directory.CreateDirectory(folder);

        string? worktree = null;
        AgentRunResult run;
        try
        {
            if (git is not null && worktreeRoot is not null && integrationBranch?.Invoke() is { } branch
                && await git.ResolveBranchAsync(branch, cancellationToken).ConfigureAwait(false) is { } resolved)
            {
                worktree = Path.Combine(worktreeRoot, WorktreeNamePrefix + Guid.NewGuid().ToString("N")[..8]);
                await git.AddDetachedWorktreeAsync(worktree, resolved.Commit, cancellationToken).ConfigureAwait(false);
            }

            var request = new AgentRunRequest(
                AgentRole.Research,
                worktree ?? workingDirectory,
                PromptLibrary.SystemPrompt(AgentRole.Research),
                BuildPrompt(title, body, readable),
                role ?? RoleConfig.ResearchDefault,
                [],
                PromptLibrary.OutputSchema(AgentRole.Research),
                folder,
                ReadOnlyFolders: readable.Count > 0 ? readable : null,
                Runner: config is null ? null : RunnerKinds.Resolve(config, role ?? RoleConfig.ResearchDefault),
                ApiKeyVariable: config is null ? null : RunnerKinds.KeyVariable(config));

            run = await runner.RunAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (worktree is not null && Directory.Exists(worktree))
            {
                await git!.RemoveWorktreeAsync(worktree).ConfigureAwait(false);
            }
        }

        if (!run.Succeeded)
        {
            throw new InvalidOperationException("The research run failed: " + (string.IsNullOrWhiteSpace(run.Error) ? "no error given." : run.Error));
        }

        if (run.StructuredOutput is not { ValueKind: JsonValueKind.Object } json)
        {
            throw new InvalidOperationException("The research run returned no structured output.");
        }

        var result = Parse(json, out var report);
        Directory.CreateDirectory(researchFolder);
        var path = Path.Combine(researchFolder, taskNumber + ".md");
        await File.WriteAllTextAsync(path, Render(title, report, result.UnreadSources, result.Proposals), new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        return result with { ReportPath = path };
    }

    /// <summary>
    /// The approved folders that hold the private folders the task names (none when it names none). Throws when a named folder is
    /// not inside an approved one: the run must not go on with the source silently missing (ADR 0117).
    /// </summary>
    private IReadOnlyList<string> ReadableFolders(string text)
    {
        var named = ResearchFolderPaths.Named(text, Path.GetFullPath(workingDirectory), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (named.Count == 0)
        {
            return [];
        }

        var approved = (approvedFolders?.List() ?? []).Where(f => Path.IsPathFullyQualified(f)).ToList();
        var missing = named.Where(n => !approved.Any(f => ResearchFolderPaths.Contains(f, n))).ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "The task names a private folder that no person approved for research runs: " + string.Join(", ", missing)
                + ". A person approves a folder with 'autopilot workspace research-folder add <folder> --project <project>'; the run did not start.");
        }

        return approved.Where(f => named.Any(n => ResearchFolderPaths.Contains(f, n))).ToList();
    }

    public static string BuildPrompt(string title, string body, IReadOnlyList<string>? readableFolders = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Research task:").AppendLine().AppendLine(title.Trim());
        if (!string.IsNullOrWhiteSpace(body))
        {
            sb.AppendLine().AppendLine(body.Trim());
        }

        if (readableFolders is { Count: > 0 })
        {
            sb.AppendLine().AppendLine("A person approved these folders outside the repository for reading (Read, Grep and Glob only):");
            foreach (var f in readableFolders)
            {
                sb.AppendLine("- " + f);
            }
        }

        sb.AppendLine().AppendLine("Write the report, name what you could not read, and give follow-up proposals only where they are worth a task.");
        return sb.ToString();
    }

    /// <summary>Reads the agent's JSON. A report that is missing or empty fails the run; entries of the lists that are not text are dropped.</summary>
    public static ResearchResult Parse(JsonElement json, out string report)
    {
        report = json.TryGetProperty("report", out var r) && r.ValueKind == JsonValueKind.String ? (r.GetString() ?? string.Empty).Trim() : string.Empty;
        if (report.Length == 0)
        {
            throw new InvalidOperationException("The research run returned an empty report.");
        }

        var unread = new List<string>();
        if (json.TryGetProperty("unreadSources", out var u) && u.ValueKind == JsonValueKind.Array)
        {
            unread.AddRange(u.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!.Trim()).Where(s => s.Length > 0));
        }

        var proposals = new List<ResearchProposal>();
        if (json.TryGetProperty("proposals", out var p) && p.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in p.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object))
            {
                var t = item.TryGetProperty("title", out var tt) && tt.ValueKind == JsonValueKind.String ? tt.GetString()!.Trim() : string.Empty;
                var d = item.TryGetProperty("description", out var dd) && dd.ValueKind == JsonValueKind.String ? dd.GetString()!.Trim() : string.Empty;
                var tests = item.TryGetProperty("acceptanceTests", out var at) && at.ValueKind == JsonValueKind.Array
                    ? at.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!.Trim()).Where(s => s.Length > 0).ToList()
                    : [];
                if (t.Length > 0)
                {
                    proposals.Add(new ResearchProposal(t, d, tests));
                }
            }
        }

        return new ResearchResult(string.Empty, unread, proposals);
    }

    public static string Render(string title, string report, IReadOnlyList<string> unreadSources, IReadOnlyList<ResearchProposal> proposals)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# " + title.Trim()).AppendLine().AppendLine(report.Trim()).AppendLine();
        sb.AppendLine("## Not read").AppendLine();
        if (unreadSources.Count == 0)
        {
            sb.AppendLine("Nothing was left unread.");
        }

        foreach (var s in unreadSources)
        {
            sb.AppendLine("- " + s);
        }

        sb.AppendLine().AppendLine("## Proposals").AppendLine();
        if (proposals.Count == 0)
        {
            sb.AppendLine("None.");
        }

        for (var i = 0; i < proposals.Count; i++)
        {
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{i + 1}. {proposals[i].Title}: {proposals[i].Description}"));
        }

        return sb.ToString();
    }
}
