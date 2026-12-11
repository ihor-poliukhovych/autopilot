using System.Text.RegularExpressions;
using Autopilot.Core.Git;
using Autopilot.Core.Paths;
using Autopilot.Core.Process;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Analysis;

/// <summary>
/// Looks at a folder and suggests every project setting, each with the file or rule behind it. It is
/// deterministic, uses no language model and no network, and only reads the folder (git is asked read-only
/// questions). Nothing is written.
/// </summary>
public static partial class ProjectAnalyzer
{
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(30);

    public static async Task<ProjectAnalysis> AnalyzeAsync(string folder, CancellationToken ct = default, string? remote = null)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            throw new ArgumentException("Choose a folder first.");
        }

        var requested = Path.GetFullPath(folder.Trim());
        if (!Directory.Exists(requested))
        {
            throw new ArgumentException($"The folder {requested} does not exist.");
        }

        var warnings = new List<string>();
        var (root, gitRoot) = await FindRootAsync(requested, warnings, ct).ConfigureAwait(false);
        var isGit = gitRoot is not null;
        var remotes = isGit ? await ReadRemotesAsync(root, ct).ConfigureAwait(false) : [];
        var gitAuthor = isGit ? await ReadGitAuthorAsync(root, ct).ConfigureAwait(false) : null;
        // ADR 0145: the remote of the analysis is the one given, else the one the base branch tracks, else origin, else the only remote.
        var fallbackRemote = remote ?? remotes.FirstOrDefault()?.Name ?? "origin";
        var (baseBranch, candidates) = isGit ? await ChooseBaseBranchAsync(root, fallbackRemote, ct).ConfigureAwait(false) : (new Detected("main", "This folder is not a git repository, so there is no branch yet; main is the usual name", Confidence.Low), []);

        var tracked = isGit && remote is null ? TrackedRemote.Read(root, baseBranch.Value) : null;
        remote = tracked is not null && remotes.Any(r => r.Name == tracked) ? tracked : fallbackRemote;
        var (index, readFrom) = isGit ? await IndexAsync(root, baseBranch.Value, remote, warnings, ct).ConfigureAwait(false) : (FolderIndex.Build(root), null);
        if (index.Truncated)
        {
            warnings.Add($"The folder is very large; only the first {FolderIndex.MaxEntries} entries were looked at.");
        }

        var stacks = StackDetector.Detect(index);
        var (build, test, checks) = StackDetector.Commands(index, stacks, warnings);
        var setup = StackDetector.Setup(index, stacks);
        var writable = StackDetector.WritablePaths(index, stacks, warnings);
        var agentCommands = StackProfile.AgentCommands(index, stacks);
        var testPaths = StackProfile.TestPaths(index, stacks, warnings);
        var tools = StackProfile.RequiredTools(index, stacks);
        var risk = PathSuggester.RiskPaths(index, stacks);
        var context = PathSuggester.Context(index, warnings);
        var (taskSource, ado) = ChooseTaskSource(remotes);
        var (key, displayName) = ChooseNames(root, remotes);

        var needs = new List<NeedsInput>();
        if (!isGit)
        {
            needs.Add(new NeedsInput("gitRepository", "This folder is not a git repository. Run 'git init' and make a first commit, or pick the repository's top folder."));
        }

        if (stacks.Count == 0)
        {
            warnings.Add("No project file was recognised (.NET, Node, Python, Go, Rust, Maven or Gradle).");
        }

        if (build is null)
        {
            needs.Add(new NeedsInput("buildCommand", "No build command could be detected. Which command builds the project from a clean checkout?"));
        }
        else if (build.Confidence == Confidence.Low)
        {
            needs.Add(new NeedsInput("buildCommand", $"The build command is a low-confidence guess ({build.Evidence}). Is it right?"));
        }
        else if (checks.Count > 0)
        {
            needs.Add(new NeedsInput("buildCommand", $"The build command also runs these checks after the build: {string.Join(", ", checks.Select(c => c.Value))}. Keep the ones your pull request check runs and remove the others."));
        }

        if (test is null)
        {
            needs.Add(new NeedsInput("testCommand", "No test command could be detected. Which command runs the tests?"));
        }
        else if (test.Confidence == Confidence.Low)
        {
            needs.Add(new NeedsInput("testCommand", $"The test command is a low-confidence guess ({test.Evidence}). Is it right?"));
        }

        if (writable.Count == 0)
        {
            needs.Add(new NeedsInput("writablePaths", "No source or test folder was found. Which folders may the agent change?"));
        }

        if (isGit && baseBranch.Confidence == Confidence.Low)
        {
            needs.Add(new NeedsInput("baseBranch", $"Which branch should agent work start from? ({baseBranch.Evidence})"));
        }
        else if (isGit && baseBranch.Confidence == Confidence.Medium && baseBranch.Evidence.Contains("More than one long-lived branch", StringComparison.Ordinal))
        {
            needs.Add(new NeedsInput("baseBranch", $"Is {baseBranch.Value} the branch your team branches from and opens pull requests into? ({baseBranch.Evidence})"));
        }

        if (ado is not null)
        {
            needs.Add(new NeedsInput("ado.tokenVariable", "Name of the environment variable that holds your Azure DevOps token (the default is AUTOPILOT_ADO_PAT). Set it before the connection check; its value is never stored."));
        }

        return new ProjectAnalysis
        {
            Folder = root,
            IsGitRepository = isGit,
            GitRoot = gitRoot,
            Remotes = remotes,
            Remote = remote,
            GitAuthor = gitAuthor,
            BaseBranch = baseBranch,
            BaseBranchCandidates = candidates,
            ReadFrom = readFrom,
            Stacks = stacks,
            Build = build,
            Test = test,
            Setup = setup,
            Checks = checks,
            WritablePaths = writable,
            AgentCommands = agentCommands,
            TestPaths = testPaths,
            Tools = tools,
            RiskPaths = risk,
            Context = context,
            TaskSource = taskSource,
            AzureDevOps = ado,
            Key = key,
            DisplayName = displayName,
            NeedsInput = needs,
            Warnings = warnings,
        };
    }

    /// <summary>The repository's top folder when the folder is inside one: the whole repository is analyzed then.</summary>
    private static async Task<(string Root, Detected? GitRoot)> FindRootAsync(string folder, List<string> warnings, CancellationToken ct)
    {
        if (Directory.Exists(Path.Combine(folder, ".git")) || File.Exists(Path.Combine(folder, ".git")))
        {
            return (folder, new Detected(folder, ".git found in this folder", Confidence.High));
        }

        var gitRoot = await GitClient.FindRepositoryRootAsync(folder, ct).ConfigureAwait(false);
        if (gitRoot is null)
        {
            return (folder, null);
        }

        var root = InTheFolderSpelling(folder, gitRoot);
        warnings.Add($"{folder} is inside the git repository at {root}. The whole repository is analyzed, because a project is always a whole repository.");
        return (root, new Detected(root, $"git rev-parse --show-toplevel from {folder}", Confidence.High));
    }

    /// <summary>
    /// The repository root written the way the chosen folder is written: git resolves symbolic links
    /// (on macOS /var/... comes back as /private/var/...), and the folder the person chose should stay as they wrote it.
    /// </summary>
    private static string InTheFolderSpelling(string folder, string gitRoot)
    {
        for (var current = new DirectoryInfo(folder); current is not null; current = current.Parent)
        {
            if (SamePathComparer.Same(current.FullName, gitRoot))
            {
                return Path.TrimEndingDirectorySeparator(current.FullName);
            }
        }

        return gitRoot;
    }

    /// <summary>
    /// The files of the base commit: origin/&lt;base&gt; when the local branch is only behind it, else the local branch.
    /// The checks and the runs use the same commit, so what is detected is what they build. The working tree is read only
    /// when the base has no commit with files yet.
    /// </summary>
    private static async Task<(FolderIndex Index, Detected ReadFrom)> IndexAsync(string root, string branch, string remote, List<string> warnings, CancellationToken ct)
    {
        var git = new GitClient(root);
        var resolution = await git.ResolveBaseAsync(branch, remote, ct).ConfigureAwait(false);
        if (resolution is not null)
        {
            var commit = resolution.Branch.Commit;
            var list = await RunGitAsync(root, ["ls-tree", "-r", "-t", "-l", "-z", commit], ct).ConfigureAwait(false);
            var index = list.Succeeded ? FolderIndex.FromCommit(root, commit, list.StandardOutput) : null;
            if (index is not null && index.Files.Any())
            {
                var current = await git.GetCurrentBranchAsync(ct).ConfigureAwait(false);
                var evidence = $"The files of {resolution.Branch.ShortRef} ({commit[..Math.Min(12, commit.Length)]}), the base the checks and runs use, not the working tree"
                    + (resolution.Note is { } note ? $"; {note}" : string.Empty)
                    + (current is not null && current != branch ? $"; {current} is checked out and was not read" : string.Empty);
                if (resolution.StaleLocal)
                {
                    warnings.Add($"The {resolution.Note}. Detection and checks use that old code: push the local commits or merge {remote}/{branch} into it.");
                }

                return (index, new Detected(resolution.Branch.ShortRef, evidence, Confidence.High));
            }
        }

        warnings.Add($"The base branch {branch} has no commit with files yet, so the files in the folder were read. The checks and runs use only committed files.");
        return (FolderIndex.Build(root), new Detected("working tree", $"{branch} has no commit with files yet", Confidence.Low));
    }

    internal static async Task<GitIdentity?> ReadGitAuthorAsync(string root, CancellationToken ct)
    {
        var name = await RunGitAsync(root, ["config", "--get", "user.name"], ct).ConfigureAwait(false);
        var email = await RunGitAsync(root, ["config", "--get", "user.email"], ct).ConfigureAwait(false);
        var n = name.Succeeded ? name.StandardOutput.Trim() : string.Empty;
        var e = email.Succeeded ? email.StandardOutput.Trim() : string.Empty;
        return n.Length == 0 || e.Length == 0 ? null : new GitIdentity(n, e);
    }

    private static async Task<IReadOnlyList<RemoteInfo>> ReadRemotesAsync(string root, CancellationToken ct)
    {
        var result = await RunGitAsync(root, ["config", "--get-regexp", @"^remote\..*\.url$"], ct).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return [];
        }

        var remotes = new List<RemoteInfo>();
        foreach (var line in result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var match = RemoteLine().Match(line);
            if (match.Success)
            {
                remotes.Add(RemoteUrl.Parse(match.Groups["name"].Value, match.Groups["url"].Value));
            }
        }

        return [.. remotes.OrderBy(r => r.Name == "origin" ? 0 : 1).ThenBy(r => r.Name, StringComparer.Ordinal)];
    }

    private static async Task<(Detected Branch, IReadOnlyList<string> Candidates)> ChooseBaseBranchAsync(string root, string defaultRemote, CancellationToken ct)
    {
        var refs = await RunGitAsync(root, ["for-each-ref", "--format=%(refname)", "refs/heads", "refs/remotes"], ct).ConfigureAwait(false);
        var local = new HashSet<string>(StringComparer.Ordinal);
        var remote = new HashSet<string>(StringComparer.Ordinal);
        if (refs.Succeeded)
        {
            foreach (var line in refs.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (line.StartsWith("refs/heads/", StringComparison.Ordinal))
                {
                    local.Add(line["refs/heads/".Length..]);
                }
                else if (line.StartsWith("refs/remotes/", StringComparison.Ordinal))
                {
                    var rest = line["refs/remotes/".Length..];
                    var slash = rest.IndexOf('/');
                    if (slash > 0 && rest[(slash + 1)..] != "HEAD")
                    {
                        remote.Add(rest[(slash + 1)..]);
                    }
                }
            }
        }

        var all = new HashSet<string>(local, StringComparer.Ordinal);
        all.UnionWith(remote);

        var head = await RunGitAsync(root, ["symbolic-ref", "--quiet", "--short", $"refs/remotes/{defaultRemote}/HEAD"], ct).ConfigureAwait(false);
        var originHead = head.Succeeded && head.StandardOutput.Trim().StartsWith(defaultRemote + "/", StringComparison.Ordinal) ? head.StandardOutput.Trim()[(defaultRemote.Length + 1)..] : null;
        var current = await new GitClient(root).GetCurrentBranchAsync(ct).ConfigureAwait(false);

        var candidates = new List<string>();
        void Add(string? name)
        {
            if (name is not null && all.Contains(name) && !candidates.Contains(name))
            {
                candidates.Add(name);
            }
        }

        Add(originHead);
        foreach (var name in LongLivedNames)
        {
            Add(name);
        }

        foreach (var release in all.Where(b => b.StartsWith("release/", StringComparison.Ordinal)).OrderByDescending(b => b, StringComparer.Ordinal))
        {
            Add(release);
        }

        Add(current);

        string Where(string name) => local.Contains(name) ? "branch" : "remote branch";
        string Ref(string name) => remote.Contains(name) ? $"{defaultRemote}/{name}" : name;

        // Long-lived branches next to the default one: a team may integrate into develop while origin/HEAD is a release branch.
        var longLived = candidates.Where(c => LongLivedNames.Contains(c, StringComparer.Ordinal) || c == originHead).ToList();
        var merges = new Dictionary<string, int>(StringComparer.Ordinal);
        if (longLived.Count > 1)
        {
            foreach (var name in longLived)
            {
                var count = await RunGitAsync(root, ["rev-list", "--count", "--merges", "--since=90.days", Ref(name)], ct).ConfigureAwait(false);
                merges[name] = count.Succeeded && int.TryParse(count.StandardOutput.Trim(), out var n) ? n : 0;
            }
        }

        string Activity(string name) => merges.TryGetValue(name, out var n) ? $"{name} ({n} merge{(n == 1 ? string.Empty : "s")} in 90 days)" : name;
        Detected Choose(string name, string evidence, Confidence confidence)
        {
            var others = candidates.Where(c => c != name).ToList();
            if (longLived.Count > 1 && confidence == Confidence.High && !evidence.Contains(" says ", StringComparison.Ordinal))
            {
                confidence = Confidence.Medium;
            }

            if (longLived.Count > 1)
            {
                evidence += $". More than one long-lived branch: {string.Join(", ", longLived.Select(Activity))}; choose the one pull requests go into";
            }

            return new Detected(name, evidence, confidence, others.Count == 0 ? null : others);
        }

        // A rules document of the repository that names the base branch wins: it is what the team wrote down.
        var docRef = originHead is not null ? Ref(originHead) : candidates.Count > 0 ? Ref(candidates[0]) : null;
        if (docRef is not null && await BaseFromRulesAsync(root, docRef, all, defaultRemote, ct).ConfigureAwait(false) is { } fromDoc)
        {
            if (!candidates.Contains(fromDoc.Branch))
            {
                candidates.Insert(0, fromDoc.Branch);
            }

            return (Choose(fromDoc.Branch, $"{fromDoc.File} on {docRef} says \"{fromDoc.Quote}\"", Confidence.High), candidates);
        }

        if (originHead is not null && candidates.Contains(originHead))
        {
            // When another long-lived branch clearly gets more merges than the default one, the team integrates there.
            var busiest = merges.Where(m => m.Key != originHead).OrderByDescending(m => m.Value).FirstOrDefault();
            if (busiest.Key is not null && busiest.Value >= 3 && busiest.Value > 2 * merges.GetValueOrDefault(originHead))
            {
                return (Choose(busiest.Key, $"{busiest.Key} has {busiest.Value} merges in 90 days, more than {defaultRemote}/HEAD ({originHead})", Confidence.Medium), candidates);
            }

            return (Choose(originHead, $"{defaultRemote}/HEAD points to {originHead}", Confidence.High), candidates);
        }

        foreach (var name in new[] { "main", "master" })
        {
            if (candidates.Contains(name))
            {
                return (Choose(name, $"The {Where(name)} {name} exists", Confidence.High), candidates);
            }
        }

        foreach (var name in new[] { "develop", "development", "dev", "trunk" })
        {
            if (candidates.Contains(name))
            {
                return (Choose(name, $"The branch {name} exists and there is no main or master", Confidence.Medium), candidates);
            }
        }

        var releaseBranch = candidates.FirstOrDefault(c => c.StartsWith("release/", StringComparison.Ordinal));
        if (releaseBranch is not null)
        {
            return (Choose(releaseBranch, "The newest release branch; there is no main, master or develop", Confidence.Low), candidates);
        }

        if (current is not null)
        {
            return (Choose(current, "The branch that is checked out; there is no main, master or develop", Confidence.Low), candidates);
        }

        return (new Detected("main", "The repository has no branch yet (no commit); main is the usual name", Confidence.Low), candidates);
    }

    /// <summary>Branch names that usually live for the whole project, next to the remote default branch.</summary>
    private static readonly string[] LongLivedNames = ["main", "master", "develop", "development", "dev", "trunk"];

    /// <summary>Rule documents that may say which branch to branch from and open pull requests into, best first.</summary>
    private static readonly string[] RuleDocuments = ["CLAUDE.md", "AGENTS.md", "CONTRIBUTING.md", ".github/CONTRIBUTING.md", "docs/CONTRIBUTING.md", ".github/pull_request_template.md", "README.md"];

    /// <summary>The first existing branch a rules document names as the one to branch from or open pull requests into.</summary>
    private static async Task<(string Branch, string File, string Quote)?> BaseFromRulesAsync(string root, string revision, HashSet<string> branches, string remote, CancellationToken ct)
    {
        foreach (var file in RuleDocuments)
        {
            var shown = await RunGitAsync(root, ["show", $"{revision}:{file}"], ct).ConfigureAwait(false);
            if (!shown.Succeeded)
            {
                continue;
            }

            foreach (Match match in BaseSentence().Matches(shown.StandardOutput))
            {
                var name = match.Groups["name"].Value.TrimEnd('.', ',', ';', ':', ')');
                if (name.StartsWith(remote + "/", StringComparison.Ordinal))
                {
                    name = name[(remote.Length + 1)..];
                }

                if (branches.Contains(name))
                {
                    var quote = match.Value.Trim();
                    return (name, file, quote.Length > 80 ? quote[..80] + "..." : quote);
                }
            }
        }

        return null;
    }

    private static (Detected Source, AzureDevOpsGuess? Ado) ChooseTaskSource(IReadOnlyList<RemoteInfo> remotes)
    {
        var azure = remotes.FirstOrDefault(r => r.Kind == RemoteUrl.AzureDevOps && r.OrganizationUrl is not null && r.Project is not null && r.Repository is not null);
        if (azure is not null)
        {
            var from = $"remote {azure.Name} ({azure.Url})";
            return (
                new Detected(ProjectRegistry.AzureDevOpsSource, $"{from} is an Azure DevOps repository", Confidence.High),
                new AzureDevOpsGuess(
                    new Detected(azure.OrganizationUrl!, $"Organisation in the address of {from}", Confidence.High),
                    new Detected(azure.Project!, $"Project in the address of {from}", Confidence.High),
                    new Detected(azure.Repository!, $"Repository in the address of {from}", Confidence.High)));
        }

        var github = remotes.FirstOrDefault(r => r.Kind == RemoteUrl.GitHub);
        if (github is not null)
        {
            return (new Detected(ProjectRegistry.LocalSource, $"remote {github.Name} is a GitHub repository; GitHub issues are not supported yet, so tasks are local files", Confidence.Medium), null);
        }

        return (new Detected(ProjectRegistry.LocalSource, remotes.Count == 0 ? "No remote is configured, so tasks are local files" : "The remote is not Azure DevOps; tasks are local files", Confidence.Medium), null);
    }

    private static (Detected Key, Detected DisplayName) ChooseNames(string root, IReadOnlyList<RemoteInfo> remotes)
    {
        var fromRemote = remotes.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.Repository) && ProjectRegistry.IsValidKey(ToKey(r.Repository)));
        var raw = fromRemote?.Repository ?? Path.GetFileName(root.TrimEnd('\\', '/'));
        var evidence = fromRemote is not null ? $"Repository name in remote {fromRemote.Name}" : "Name of the folder";
        var key = ToKey(raw);
        var valid = ProjectRegistry.IsValidKey(key);
        return (
            new Detected(valid ? key : "project", valid ? evidence : $"{evidence} is not a usable key; \"project\" is a placeholder", valid ? Confidence.High : Confidence.Low),
            new Detected(string.IsNullOrWhiteSpace(raw) ? "Project" : raw, evidence, valid ? Confidence.High : Confidence.Low));
    }

    private static string ToKey(string raw)
    {
        var key = NonKeyChars().Replace(raw.ToLowerInvariant(), "-").Trim('-', '_');
        return key.Length > ProjectRegistry.MaxKeyLength ? key[..ProjectRegistry.MaxKeyLength].Trim('-', '_') : key;
    }

    private static Task<ProcessResult> RunGitAsync(string folder, IReadOnlyList<string> arguments, CancellationToken ct) =>
        ProcessRunner.RunAsync("git", arguments, folder, GitTimeout, new Dictionary<string, string?> { ["GIT_TERMINAL_PROMPT"] = "0", ["LC_ALL"] = "C" }, ct);

    [GeneratedRegex(@"(?:branch(?:es)?\s+(?:off\s+(?:of\s+)?|from)|(?:pull\s+requests?|PRs?|merge\s+requests?)\s+(?:\w+\s+){0,2}?(?:into|to|against|targeting)|base\s+branch\s+(?:is\s+)?|merge(?:d)?\s+into)\s*(?:the\s+)?[`'""*]*(?<name>[A-Za-z0-9][A-Za-z0-9._/-]*)", RegexOptions.IgnoreCase)]
    private static partial Regex BaseSentence();

    [GeneratedRegex(@"^remote\.(?<name>.+)\.url\s+(?<url>.+)$")]
    private static partial Regex RemoteLine();

    [GeneratedRegex("[^a-z0-9_-]+")]
    private static partial Regex NonKeyChars();
}
