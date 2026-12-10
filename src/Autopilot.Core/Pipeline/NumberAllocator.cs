using System.Globalization;
using System.Text.RegularExpressions;
using Autopilot.Core.Git;
using Autopilot.Core.Workspace;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Pipeline;

/// <summary>The kinds of numbered records a project keeps: an ADR file and a <c>D-NNN</c> entry in the decisions file.</summary>
public enum NumberKind
{
    Adr,
    Decision,
}

/// <summary>
/// Hands out the next ADR or decision number of a project from the workspace database, so two agents never take
/// the same one. The counter is read and raised in one IMMEDIATE transaction. The number is also always above the
/// highest one that exists in the files of the base branch, the integration branches and the task branches
/// (<c>autopilot/*</c>) and in the checkout, so a counter that is new, lost or behind never reissues a used number.
/// <see cref="AdrNumberRepair"/> stays as the safety net for numbers taken by hand.
/// </summary>
public sealed partial class NumberAllocator(Ws workspace, string projectKey, string repositoryRoot, string adrPath, string baseBranch = "main", string decisionsFile = "DECISIONS.md", string? taskBranchPrefix = null)
{
    /// <summary>Branch prefixes whose files count, besides the base branch: the integration branches, the task branches (the project's own prefix) and the old default prefix.</summary>
    private readonly string[] _branchPrefixes = new[] { "integration/", NamingTemplates.LegacyPrefix, taskBranchPrefix }
        .Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!).Distinct(StringComparer.Ordinal).ToArray();

    public static string KindName(NumberKind kind) => kind == NumberKind.Adr ? "adr" : "decision";

    public static bool TryParseKind(string? text, out NumberKind kind)
    {
        switch ((text ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "adr": kind = NumberKind.Adr; return true;
            case "decision": kind = NumberKind.Decision; return true;
            default: kind = default; return false;
        }
    }

    /// <summary>The number as an agent writes it: four digits for an ADR, plain for a decision.</summary>
    public static string Format(NumberKind kind, int number) =>
        kind == NumberKind.Adr ? number.ToString("0000", CultureInfo.InvariantCulture) : number.ToString(CultureInfo.InvariantCulture);

    /// <summary>Gives the next free number of the kind and records it as taken.</summary>
    public async Task<int> NextAsync(NumberKind kind, CancellationToken ct = default)
    {
        // The scan runs before the transaction: git must not run while the database lock is held. A number given in
        // between is not lost: the transaction takes the larger of the counter and the scan.
        var used = await HighestUsedAsync(kind, ct).ConfigureAwait(false);
        var name = KindName(kind);
        using var connection = workspace.Open();
        Db.Execute(connection, "BEGIN IMMEDIATE");
        try
        {
            var last = Db.Query(connection, r => r.GetInt32(0),
                "SELECT last_number FROM number_counters WHERE project_key = $p AND kind = $k", ("$p", projectKey), ("$k", name)).FirstOrDefault();
            var next = Math.Max(last, used) + 1;
            Db.Execute(connection,
                "INSERT INTO number_counters (project_key, kind, last_number) VALUES ($p, $k, $n) ON CONFLICT (project_key, kind) DO UPDATE SET last_number = $n",
                ("$p", projectKey), ("$k", name), ("$n", next));
            Db.Execute(connection, "COMMIT");
            return next;
        }
        catch
        {
            Db.Execute(connection, "ROLLBACK");
            throw;
        }
    }

    /// <summary>The highest number of the kind found in the checkout and in the files of the branches that count; 0 when none.</summary>
    public async Task<int> HighestUsedAsync(NumberKind kind, CancellationToken ct = default)
    {
        var folder = (adrPath ?? string.Empty).Replace('\\', '/').Trim('/');
        var decisions = (decisionsFile ?? string.Empty).Replace('\\', '/').Trim('/');
        var highest = 0;

        // The checkout itself: a file written but not committed yet.
        if (kind == NumberKind.Adr)
        {
            var full = Path.Combine(repositoryRoot, folder);
            if (folder.Length > 0 && Directory.Exists(full))
            {
                highest = Math.Max(highest, Directory.GetFiles(full, "*.md").Select(f => AdrNumber(Path.GetFileName(f))).DefaultIfEmpty(0).Max());
            }
        }
        else if (decisions.Length > 0 && File.Exists(Path.Combine(repositoryRoot, decisions)))
        {
            highest = Math.Max(highest, HighestDecision(await File.ReadAllTextAsync(Path.Combine(repositoryRoot, decisions), ct).ConfigureAwait(false)));
        }

        var git = new GitClient(repositoryRoot);
        foreach (var revision in await RevisionsAsync(repositoryRoot, ct).ConfigureAwait(false))
        {
            if (kind == NumberKind.Adr)
            {
                if (folder.Length == 0)
                {
                    continue;
                }

                var files = await TryAsync(() => git.ListFilesAtAsync(revision, folder, ct)).ConfigureAwait(false);
                highest = Math.Max(highest, (files ?? []).Select(f => AdrNumber(f[(f.LastIndexOf('/') + 1)..])).DefaultIfEmpty(0).Max());
            }
            else if (decisions.Length > 0)
            {
                var text = await TryAsync(() => git.ReadFileAtAsync(revision, decisions, ct)).ConfigureAwait(false);
                highest = Math.Max(highest, text is null ? 0 : HighestDecision(text));
            }
        }

        return highest;
    }

    /// <summary>The refs whose files count: the base branch and the integration and task branches, local and remote.</summary>
    private async Task<IReadOnlyList<string>> RevisionsAsync(string root, CancellationToken ct)
    {
        var result = await GitClient.RunAsync(root, ["for-each-ref", "--format=%(refname)", "refs/heads", "refs/remotes"], ct).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return [];
        }

        var found = new List<string>();
        foreach (var line in result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string? name = null;
            if (line.StartsWith("refs/heads/", StringComparison.Ordinal))
            {
                name = line["refs/heads/".Length..];
            }
            else if (line.StartsWith("refs/remotes/", StringComparison.Ordinal))
            {
                var rest = line["refs/remotes/".Length..];
                var slash = rest.IndexOf('/', StringComparison.Ordinal);
                name = slash < 0 ? null : rest[(slash + 1)..];
            }

            if (name is not null && (name == baseBranch || _branchPrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal))))
            {
                found.Add(line);
            }
        }

        return found;
    }

    private static async Task<T?> TryAsync<T>(Func<Task<T>> read)
        where T : class
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is GitException or InvalidOperationException)
        {
            // A branch without the folder or the file: nothing to count there.
            return null;
        }
    }

    private static int AdrNumber(string fileName) =>
        AdrFile().Match(fileName) is { Success: true } m ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;

    private static int HighestDecision(string text) =>
        DecisionHeading().Matches(text).Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).DefaultIfEmpty(0).Max();

    [GeneratedRegex(@"^(\d{4})-.+\.md$")]
    private static partial Regex AdrFile();

    [GeneratedRegex(@"^#{2,3} D-(\d{1,6})\b", RegexOptions.Multiline)]
    private static partial Regex DecisionHeading();
}

/// <summary>
/// What an implementer needs to run <c>autopilot adr next</c> for its own project: the key, the folder of the running
/// build (put first on PATH, so it is the same build as the pool) and the workspace.
/// </summary>
public sealed record AdrNumberCli(string ProjectKey, string BuildFolder, string WorkspaceRoot)
{
    /// <summary>The shell lines the implementer may run, each with its own project fixed (the policy checks <c>--project</c>).</summary>
    public IReadOnlyList<string> Commands =>
    [
        $"autopilot adr next --project {ProjectKey}",
        $"autopilot adr next --project {ProjectKey} --kind adr",
        $"autopilot adr next --project {ProjectKey} --kind decision",
    ];

    public AgentEnvironment Environment => new(BuildFolder, Path.Combine(BuildFolder, OperatingSystem.IsWindows() ? "autopilot.exe" : "autopilot"), WorkspaceRoot);

    /// <summary>Added to the implementer's prompt: the exact command lines it may run.</summary>
    public string PromptNote =>
        "\n\n## Record numbers\n\nWhen this change adds an ADR in the ADR folder or a D- entry to the decisions file, do not guess its number: "
        + $"run `autopilot adr next --project {ProjectKey}` for an ADR (it prints four digits) or `autopilot adr next --project {ProjectKey} --kind decision` for a D- entry, "
        + "and use that number. Each call hands out a number once, so call it once per record and keep the number. Run the command exactly as written.\n";
}
