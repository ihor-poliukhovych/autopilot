using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Paths;

namespace Autopilot.Core.Knowledge;

/// <summary>What the publisher is asked to open or update: the one draft pull request of the knowledge base branch.</summary>
public sealed record KbPullRequestRequest(string Branch, string BaseBranch, string Title, string Body);

/// <summary>The draft pull request of the knowledge base branch. <paramref name="Created"/> is false when an open one was updated.</summary>
public sealed record KbPullRequest(int Number, string Url, bool Created);

/// <summary>
/// The project's publisher for the knowledge base pull request (GitHub or Azure DevOps). It finds the open pull request
/// of the branch and updates its title and description, or opens a draft one. It never marks it ready and never merges it.
/// The branch is already pushed when it is called.
/// </summary>
public interface IKbPullRequests
{
    Task<KbPullRequest> EnsureDraftAsync(KbPullRequestRequest request, CancellationToken ct);

    /// <summary>True while pull request <paramref name="number"/> is open; false once it was merged or closed. Throws when it cannot tell.</summary>
    Task<bool> IsOpenAsync(int number, CancellationToken ct);
}

/// <summary>One file the knowledge base branch changes against the base branch. State is added, modified or deleted.</summary>
public sealed record KbPendingFile(string Path, string State);

/// <summary>The changes that wait in the knowledge base pull request. Number and Url are null while none was opened.</summary>
public sealed record KbPending(string Branch, int? Number, string? Url, IReadOnlyList<KbPendingFile> Files);

/// <summary>A read of the branch: what is pending, and the base ref and commit it was compared with (null when there is no base branch).</summary>
public sealed record KbBranchRead(KbPending Pending, string? BaseRef, string? BaseCommit);

/// <summary>How a save was kept: on the branch with a pull request, or as uncommitted files in the project folder.</summary>
public sealed record KbUpdateOutcome(string Mode, string? Branch, int? Number, string? Url, IReadOnlyList<KbPendingFile> Files, string? Commit)
{
    public const string PullRequestMode = "pull-request";
    public const string WorkingTreeMode = "working-tree";
}

/// <summary>
/// Keeps knowledge base changes (entries, accepted proposals, decision records) on one dedicated branch (ADR 0030).
/// The branch is named by the project's branch template and cut from the project's base branch. It lives in its own
/// worktree, so the project's checked-out branch and the base branch are never touched. Every save is one commit under
/// the person's configured git identity, followed by a push (never forced) and the project's publisher, which opens or
/// updates ONE draft pull request. Autopilot never merges it.
/// </summary>
public sealed class KbUpdateBranch(string repositoryFolder, string dataFolder, AutopilotConfig config, IKbPullRequests? publisher)
{
    /// <summary>The project's remote (ADR 0145), not a fixed "origin".</summary>
    private string Remote => config.Remote;

    public const string StateFile = "kb-updates.json";
    private const string Subject = "Knowledge base updates";

    private static readonly SemaphoreSlim Gate = new(1, 1);

    private readonly GitClient _git = new(repositoryFolder);

    /// <summary>For tests only: sees each git question of the read path before it runs, in the caller's async flow.</summary>
    internal static AsyncLocal<Action<IReadOnlyList<string>>?> GitObserver { get; } = new();

    private static void Observe(params string[] arguments) => GitObserver.Value?.Invoke(arguments);

    /// <summary>The branch name: the project's branch template rendered for a work item "kb/updates".</summary>
    public string BranchName => NamingTemplates.Branch(config, Item);

    /// <summary>
    /// The pull request title, made the way the pipeline titles its pull requests: "docs(kb): knowledge base updates"
    /// in a project with conventional commits (a repository that checks titles accepts it), else the title template.
    /// </summary>
    public string PullRequestTitle => CommitMessages.PullRequestTitle(config.CommitStyle, Item) ?? NamingTemplates.PullRequestTitle(config, Item);

    /// <summary>The folder of the branch's own worktree. It sits in the project's data folder, outside the repository.</summary>
    public string WorktreeFolder => Path.Combine(dataFolder, "kb-updates");

    private static WorkItem Item { get; } = new("kb/updates", Subject, string.Empty, ["docs", "scope:kb"]);

    /// <summary>True when changes can go to a branch and a pull request: a git repository, the remote origin and a publisher.</summary>
    public async Task<bool> IsAvailableAsync(CancellationToken ct)
    {
        if (publisher is null || !Directory.Exists(repositoryFolder))
        {
            return false;
        }

        try
        {
            Observe("remote");
            return (await _git.ListRemotesAsync(ct).ConfigureAwait(false)).Contains(Remote, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Runs <paramref name="write"/> against the folder of the branch's worktree (brought up to date first), then commits
    /// what it wrote, pushes the branch and opens or updates the draft pull request. One save at a time per process.
    /// </summary>
    public async Task<(T Result, KbUpdateOutcome Outcome)> SaveAsync<T>(Func<string, T> write, string summary, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var folder = await PrepareAsync(ct).ConfigureAwait(false);
            await RequireIdentityAsync(folder, ct).ConfigureAwait(false);
            T result;
            try
            {
                result = write(folder);
            }
            catch
            {
                // A refused or failed write leaves nothing half written on the branch.
                await DiscardAsync(folder, ct).ConfigureAwait(false);
                throw;
            }

            return (result, await CommitAndPublishAsync(folder, summary, ct).ConfigureAwait(false));
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// The files the branch changes against the base branch, with the pull request that carries them. The pull request
    /// host is asked whether the pull request was merged or closed only with <paramref name="checkRetired"/>; without it
    /// only an answer stored earlier counts, so a read needs no network.
    /// </summary>
    public async Task<KbPending> PendingAsync(CancellationToken ct, bool checkRetired = false) =>
        (await ReadAsync(checkRetired, null, ct).ConfigureAwait(false)).Pending;

    /// <summary>
    /// <see cref="PendingAsync"/> with the base ref and commit the answer was computed against.
    /// <paramref name="timing"/> is told how long each phase took.
    /// </summary>
    public async Task<KbBranchRead> ReadAsync(bool checkRetired, Action<string, TimeSpan>? timing, CancellationToken ct)
    {
        var branch = BranchName;
        var state = ReadState();
        var watch = Stopwatch.StartNew();
        void Done(string phase)
        {
            timing?.Invoke(phase, watch.Elapsed);
            watch.Restart();
        }

        Observe("resolve-base", config.BaseBranch);
        var baseRef = await _git.ResolveBaseAsync(config.BaseBranch, config.Remote, ct).ConfigureAwait(false);
        Done("resolve base");
        Observe("rev-parse", "--verify", $"refs/heads/{branch}^{{commit}}");
        var head = await _git.TryGetCommitAsync("refs/heads/" + branch, ct).ConfigureAwait(false);
        Done("read branch head");

        KbBranchRead Result(KbPending pending) => new(pending, baseRef?.Branch.Ref, baseRef?.Branch.Commit);
        var nothing = new KbPending(branch, null, null, []);
        if (baseRef is null || head is null)
        {
            return Result(nothing);
        }

        Observe("merge-base", "--is-ancestor", head, baseRef.Branch.Commit);
        var merged = await _git.IsAncestorAsync(head, baseRef.Branch.Commit, ct).ConfigureAwait(false);
        Done("check ancestry");
        if (merged)
        {
            return Result(nothing);
        }

        var files = await ChangedFilesAsync(baseRef.Branch.Commit, head, ct).ConfigureAwait(false);
        Done("list changed files");
        if (files.Count == 0)
        {
            return Result(nothing);
        }

        // A merged or closed pull request ends what was pending, even when the base branch changed a file since (a squash
        // merge leaves the branch with an older copy, so the diff alone never becomes empty).
        var retired = checkRetired
            ? await IsRetiredAsync(state, head, ct).ConfigureAwait(false)
            : publisher is not null && string.Equals(state?.RetiredHead, head, StringComparison.Ordinal);
        return Result(retired ? nothing : new KbPending(branch, state?.Number, state?.Url, files));
    }

    /// <summary>The commit <paramref name="reference"/> points at, or null. One cheap read, to see whether a base branch moved.</summary>
    public static Task<string?> CommitOfAsync(string repositoryFolder, string reference, CancellationToken ct)
    {
        Observe("rev-parse", "--verify", reference + "^{commit}");
        return new GitClient(repositoryFolder).TryGetCommitAsync(reference, ct);
    }

    /// <summary>The worktree folder when <paramref name="relativePath"/> is a pending change, else null. The page reads pending files from it.</summary>
    public async Task<string?> FolderIfPendingAsync(string relativePath, CancellationToken ct, bool checkRetired = false)
    {
        var pending = await PendingAsync(ct, checkRetired).ConfigureAwait(false);
        var wanted = relativePath.Replace('\\', '/').Trim().Trim('/');
        return Directory.Exists(WorktreeFolder) && pending.Files.Any(f => string.Equals(f.Path, wanted, StringComparison.OrdinalIgnoreCase))
            ? WorktreeFolder
            : null;
    }

    private async Task<string> PrepareAsync(CancellationToken ct)
    {
        var branch = BranchName;
        // Best effort: a project that cannot reach its remote still works from the refs it has.
        await GitClient.RunAsync(repositoryFolder, ["fetch", "--quiet", Remote], ct).ConfigureAwait(false);
        var baseRef = await _git.ResolveBaseAsync(config.BaseBranch, config.Remote, ct).ConfigureAwait(false)
            ?? throw new GitException($"The base branch '{config.BaseBranch}' was not found, so the knowledge base branch cannot be cut from it.");
        var baseCommit = baseRef.Branch.Commit;
        var local = await _git.TryGetCommitAsync("refs/heads/" + branch, ct).ConfigureAwait(false);
        var remote = await _git.TryGetCommitAsync($"refs/remotes/{Remote}/{branch}", ct).ConfigureAwait(false);
        var folder = Path.GetFullPath(WorktreeFolder);

        foreach (var other in await _git.WorktreesOfBranchAsync(branch, ct).ConfigureAwait(false))
        {
            // git reports the worktree with links resolved (on macOS /var/... comes back as /private/var/...).
            if (!SamePathComparer.Same(other, folder))
            {
                throw new GitException($"The branch '{branch}' is checked out in {other}. Check out another branch there, then save again.");
            }
        }

        if (!File.Exists(Path.Combine(folder, ".git")))
        {
            if (Directory.Exists(folder))
            {
                await _git.RemoveWorktreeAsync(folder, ct).ConfigureAwait(false);
            }

            await GitClient.RunAsync(repositoryFolder, ["worktree", "prune"], ct).ConfigureAwait(false);
            if (local is null)
            {
                var start = remote is not null && !await _git.IsAncestorAsync(remote, baseCommit, ct).ConfigureAwait(false) ? remote : baseCommit;
                await _git.AddWorktreeAsync(folder, branch, start, ct).ConfigureAwait(false);
            }
            else
            {
                await _git.AddBranchWorktreeAsync(folder, branch, ct).ConfigureAwait(false);
            }
        }
        else
        {
            await DiscardAsync(folder, ct).ConfigureAwait(false);
        }

        // Bring the branch to where it belongs: the base branch once its pull request was merged, or the remote branch when that moved ahead.
        var head = (await GitClient.RunAsync(folder, ["rev-parse", "HEAD"], ct).ConfigureAwait(false)).StandardOutput.Trim();
        var target = head;
        if (await _git.IsAncestorAsync(head, baseCommit, ct).ConfigureAwait(false))
        {
            target = baseCommit;
        }
        else if (remote is not null && remote != head && await _git.IsAncestorAsync(head, remote, ct).ConfigureAwait(false))
        {
            target = remote;
        }

        if (target != head)
        {
            await _git.ResetHardAsync(folder, target, ct).ConfigureAwait(false);
        }

        // The pull request of what is on the branch was merged or closed: the branch starts again from the base branch.
        // A merge commit that takes the base branch's files keeps the push a fast-forward and cannot conflict, where a
        // plain merge does when the base branch changed a file again after a squash merge.
        if (await IsRetiredAsync(ReadState(), target, ct).ConfigureAwait(false))
        {
            await RestartFromBaseAsync(folder, target, baseCommit, ct).ConfigureAwait(false);
        }

        // A base branch that moved on (also after a squash merge of an earlier pull request) is merged in, so the next
        // pull request holds only what is still different. A conflict is left for the person; nothing is half merged.
        if (!(await GitClient.RunAsync(folder, ["merge-base", "--is-ancestor", baseCommit, "HEAD"], ct).ConfigureAwait(false)).Succeeded)
        {
            var merge = await GitClient.RunAsync(folder, ["merge", "--no-edit", "-m", $"docs(kb): merge {StripHeads(config.BaseBranch)} into the knowledge base branch", baseCommit], ct).ConfigureAwait(false);
            if (!merge.Succeeded)
            {
                await GitClient.RunAsync(folder, ["merge", "--abort"], ct).ConfigureAwait(false);
                throw new GitException($"The knowledge base branch '{branch}' conflicts with '{config.BaseBranch}'. Resolve it in the pull request, then save again.");
            }
        }

        return folder;
    }

    // True when the pull request stored for the branch was merged or closed. The answer is stored with the branch head it
    // was given for, so later reads do not ask again; a publisher that cannot tell counts as open, so nothing is hidden.
    // Only a save and an explicit check of the page call this: a plain read never asks the host.
    private async Task<bool> IsRetiredAsync(State? state, string head, CancellationToken ct)
    {
        if (state is null || publisher is null)
        {
            return false;
        }

        if (string.Equals(state.RetiredHead, head, StringComparison.Ordinal))
        {
            return true;
        }

        if (state.Number is not { } number)
        {
            return false;
        }

        bool open;
        try
        {
            open = await publisher.IsOpenAsync(number, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }

        if (open)
        {
            return false;
        }

        WriteState(state with { Number = null, Url = null, RetiredHead = head });
        return true;
    }

    private async Task RestartFromBaseAsync(string folder, string head, string baseCommit, CancellationToken ct)
    {
        var baseTree = (await Checked(folder, ["rev-parse", baseCommit + "^{tree}"], ct).ConfigureAwait(false)).Trim();
        var headTree = (await Checked(folder, ["rev-parse", head + "^{tree}"], ct).ConfigureAwait(false)).Trim();
        if (baseTree == headTree && await _git.IsAncestorAsync(baseCommit, head, ct).ConfigureAwait(false))
        {
            return;
        }

        await RequireIdentityAsync(folder, ct).ConfigureAwait(false);
        var message = $"docs(kb): start the knowledge base branch again from {StripHeads(config.BaseBranch)}";
        var commit = (await Checked(folder, ["commit-tree", baseTree, "-p", head, "-p", baseCommit, "-m", message], ct).ConfigureAwait(false)).Trim();
        await _git.ResetHardAsync(folder, commit, ct).ConfigureAwait(false);
    }

    // Checked before anything is written, so a missing identity cannot leave a change that was accepted but never committed.
    private static async Task RequireIdentityAsync(string folder, CancellationToken ct)
    {
        foreach (var key in new[] { "user.name", "user.email" })
        {
            var value = await GitClient.RunAsync(folder, ["config", "--get", key], ct).ConfigureAwait(false);
            if (!value.Succeeded || string.IsNullOrWhiteSpace(value.StandardOutput))
            {
                throw new GitException("Git has no user.name and user.email for this project, so the change cannot be committed. Set them (git config user.name, git config user.email), then save again.");
            }
        }
    }

    private static async Task DiscardAsync(string folder, CancellationToken ct)
    {
        await GitClient.RunAsync(folder, ["reset", "--hard", "--quiet"], ct).ConfigureAwait(false);
        await GitClient.RunAsync(folder, ["clean", "-fdq"], ct).ConfigureAwait(false);
    }

    private async Task<KbUpdateOutcome> CommitAndPublishAsync(string folder, string summary, CancellationToken ct)
    {
        var branch = BranchName;
        await Checked(folder, ["add", "--all"], ct).ConfigureAwait(false);
        var status = await Checked(folder, ["status", "--porcelain"], ct).ConfigureAwait(false);
        string? commit = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            // The person's own git identity: nothing is set here, so the repository's user.name and user.email apply.
            var message = CommitMessage(summary);
            var result = await GitClient.RunAsync(folder, ["commit", "--quiet", "--no-verify", "--no-edit", "-m", message], ct).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                var detail = result.StandardError.Trim() + result.StandardOutput.Trim();
                throw new GitException($"The commit on '{branch}' failed. Check that git user.name and user.email are set. {detail}".Trim());
            }

            commit = (await Checked(folder, ["rev-parse", "HEAD"], ct).ConfigureAwait(false)).Trim();
        }

        var baseRef = await _git.ResolveBaseAsync(config.BaseBranch, config.Remote, ct).ConfigureAwait(false)
            ?? throw new GitException($"The base branch '{config.BaseBranch}' was not found.");
        var head = (await Checked(folder, ["rev-parse", "HEAD"], ct).ConfigureAwait(false)).Trim();
        var files = await ChangedFilesAsync(baseRef.Branch.Commit, head, ct).ConfigureAwait(false);
        if (files.Count == 0)
        {
            return new KbUpdateOutcome(KbUpdateOutcome.PullRequestMode, branch, null, null, [], commit);
        }

        // Never forced: a remote branch that has other commits makes the push fail and nothing is overwritten.
        var push = await GitClient.RunAsync(folder, ["push", "--set-upstream", Remote, $"refs/heads/{branch}:refs/heads/{branch}"], ct).ConfigureAwait(false);
        if (!push.Succeeded)
        {
            throw new GitException($"git push of '{branch}' to {Remote} failed: {push.StandardError.Trim()}");
        }

        KbPullRequest pr;
        try
        {
            pr = await publisher!.EnsureDraftAsync(new KbPullRequestRequest(branch, StripHeads(config.BaseBranch), PullRequestTitle, Description(files)), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new GitException($"The change is committed and pushed on '{branch}', but its pull request could not be opened or updated: {ex.Message} Save again, or open the pull request yourself.");
        }

        WriteState(new State(branch, pr.Number, pr.Url));
        return new KbUpdateOutcome(KbUpdateOutcome.PullRequestMode, branch, pr.Number, pr.Url, files, commit);
    }

    private string CommitMessage(string summary)
    {
        var line = string.Join(' ', summary.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        var prefix = string.Equals(config.CommitStyle, CommitStyles.Plain, StringComparison.OrdinalIgnoreCase) ? "kb: " : "docs(kb): ";
        var subject = prefix + (line.Length == 0 ? "update the knowledge base" : line);
        return subject.Length <= CommitMessages.MaxFirstLine ? subject : subject[..(CommitMessages.MaxFirstLine - 1)].TrimEnd() + "...";
    }

    private static string Description(IReadOnlyList<KbPendingFile> files)
    {
        var text = new StringBuilder();
        text.AppendLine("Knowledge base changes made in the Autopilot UI. They collect on this branch until a person merges this pull request.");
        text.AppendLine("Autopilot never merges it and never touches the base branch; agents read the base branch, so a change acts only after the merge.");
        text.AppendLine().AppendLine("Changed files:").AppendLine();
        foreach (var file in files)
        {
            text.AppendLine($"- {file.Path} ({file.State})");
        }

        return text.ToString();
    }

    private async Task<IReadOnlyList<KbPendingFile>> ChangedFilesAsync(string baseCommit, string head, CancellationToken ct)
    {
        // Files the branch touched since it left the base branch; then what really differs from the base branch now
        // (a file that was merged by squash is the same as on the base branch and is no longer a change).
        string[] touchedArguments = ["-c", "core.quotepath=false", "diff", "--name-only", "--no-renames", baseCommit + "..." + head];
        Observe(touchedArguments);
        var touched = await GitClient.RunAsync(repositoryFolder, touchedArguments, ct).ConfigureAwait(false);
        var names = touched.Succeeded ? touched.StandardOutput.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
        if (names.Length == 0)
        {
            return [];
        }

        string[] statusArguments = ["--literal-pathspecs", "-c", "core.quotepath=false", "diff", "--name-status", "--no-renames", baseCommit, head, "--", .. names];
        Observe(statusArguments);
        var diff = await GitClient.RunAsync(repositoryFolder, statusArguments, ct).ConfigureAwait(false);
        if (!diff.Succeeded)
        {
            return [];
        }

        var files = new List<KbPendingFile>();
        foreach (var line in diff.StandardOutput.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('\t', 2);
            if (parts.Length < 2)
            {
                continue;
            }

            var state = parts[0].StartsWith('A') ? "added" : parts[0].StartsWith('D') ? "deleted" : "modified";
            files.Add(new KbPendingFile(parts[1].Trim(), state));
        }

        return files;
    }

    private static async Task<string> Checked(string folder, IReadOnlyList<string> args, CancellationToken ct)
    {
        var result = await GitClient.RunAsync(folder, args, ct).ConfigureAwait(false);
        return result.Succeeded
            ? result.StandardOutput
            : throw new GitException($"git {string.Join(' ', args)} failed: {result.StandardError.Trim()}");
    }

    private static string StripHeads(string branch) =>
        branch.StartsWith("refs/heads/", StringComparison.Ordinal) ? branch["refs/heads/".Length..] : branch;

    // Number and Url name the open pull request; RetiredHead is the branch head whose pull request was merged or closed.
    private sealed record State(string Branch, int? Number, string? Url, string? RetiredHead = null);

    private State? ReadState()
    {
        try
        {
            var path = Path.Combine(dataFolder, StateFile);
            return File.Exists(path) ? JsonSerializer.Deserialize<State>(File.ReadAllText(path), ConfigLoader.JsonOptions) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void WriteState(State state)
    {
        Directory.CreateDirectory(dataFolder);
        File.WriteAllText(Path.Combine(dataFolder, StateFile), JsonSerializer.Serialize(state, ConfigLoader.JsonOptions));
    }
}
