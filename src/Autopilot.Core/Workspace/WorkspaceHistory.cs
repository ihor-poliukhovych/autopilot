using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autopilot.Core.Redaction;
using Autopilot.Core.Settings;
using LibGit2Sharp;

namespace Autopilot.Core.Workspace;

/// <summary>One commit of the settings history.</summary>
public sealed record SettingsCommit(string Hash, string ShortHash, DateTimeOffset When, string Message);

/// <summary>Whether the settings of a workspace are versioned, and why not when they are not.</summary>
public sealed record SettingsHistoryStatus(bool Versioned, string? Reason);

/// <summary>
/// The workspace folder as a local git repository that tracks the settings files and nothing else (ADR 0098).
/// Every writer of a workspace project's <c>autopilot.json</c> goes through <see cref="WriteSettings"/>: it checks the
/// new text for secrets, writes the file and makes one commit <c>settings(&lt;key&gt;): &lt;changed keys&gt;</c>, all under
/// one workspace-level lock. A failed commit never fails the save: the error is logged and kept for
/// <c>autopilot doctor</c> (<see cref="Status"/>). There is no remote and nothing is pushed.
/// </summary>
public sealed class WorkspaceHistory
{
    public const string SettingsFileName = "autopilot.json";
    public const string InitialImportMessage = "settings: initial import";

    /// <summary>The files that are versioned, relative to the workspace root. The one place to add a later workspace-level file.</summary>
    public static IReadOnlyList<string> TrackedPatterns { get; } = ["projects/*/autopilot.json", "projects/*/kb-starters.json"];

    /// <summary>The file names inside a project folder that <see cref="TrackedPatterns"/> names.</summary>
    private static readonly string[] TrackedProjectFiles = ["autopilot.json", "kb-starters.json"];

    /// <summary>What the written <c>.gitignore</c> excludes: everything of the workspace that is not a setting.</summary>
    public static IReadOnlyList<string> IgnoredPatterns { get; } =
    [
        "autopilot.db*",
        "*.pid",
        "*.log",
        "*.bak*",
        "*.lock",
        "settings-history.error",
        "/projects/*/out/",
        "/projects/*/tasks/",
        "/projects/*/attachments/",
        "/projects/*/pool-master/",
        "/projects/*/research*/",
        "/projects/*/schedule-runs/",
        "/projects/*/kb-keeper/",
        "/projects/*/kb-updates*.json",
        "/projects/*/POOL-REPORT.md",
    ];

    private const string ErrorFileName = "settings-history.error";
    private const string LockFileName = "settings-history.lock";
    private const int MaxSubjectKeys = 8;
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan IndexLockWait = TimeSpan.FromSeconds(5);

    private static readonly JsonDocumentOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>
    /// False keeps the history off: the test projects turn it off (the objects git writes are read-only, which makes the
    /// temporary workspace of a test hard to delete); the secret check still runs. Never set in production.
    /// </summary>
    internal static bool Enabled { get; set; } = true;

    /// <summary>Where a failed commit is reported. Null writes a line to the error stream. Tests replace it.</summary>
    public static Action<string>? Log { get; set; }

    private readonly string _root;

    public WorkspaceHistory(string workspaceRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        _root = Path.GetFullPath(workspaceRoot);
    }

    public string Root => _root;

    /// <summary>
    /// The history of the workspace that holds <paramref name="settingsFile"/>, and the project key, when the file is
    /// <c>&lt;workspace&gt;/projects/&lt;key&gt;/autopilot.json</c>. Null for a repository-local <c>.autopilot/</c> file.
    /// </summary>
    public static (WorkspaceHistory History, string Key)? ForSettingsFile(string settingsFile)
    {
        var full = Path.GetFullPath(settingsFile);
        if (!string.Equals(Path.GetFileName(full), SettingsFileName, StringComparison.Ordinal))
        {
            return null;
        }

        var folder = Path.GetDirectoryName(full);
        var projects = folder is null ? null : Path.GetDirectoryName(folder);
        var root = projects is null ? null : Path.GetDirectoryName(projects);
        if (folder is null || projects is null || root is null
            || !string.Equals(Path.GetFileName(projects), "projects", StringComparison.Ordinal)
            || Path.GetFileName(folder) is not { Length: > 0 } key
            || !ProjectRegistry.IsValidKey(key))
        {
            return null;
        }

        return (new WorkspaceHistory(root), key);
    }

    /// <summary>
    /// Writes <paramref name="text"/> to a project's settings file. A workspace project's text is first checked for
    /// secrets (<see cref="SettingsInvalidException"/>, nothing written), then written and committed. Any other file
    /// is just written. <paramref name="message"/> overrides the commit message.
    /// </summary>
    public static void WriteSettings(string settingsFile, string text, string? message = null)
    {
        var target = ForSettingsFile(settingsFile);
        if (target is null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(settingsFile))!);
            File.WriteAllText(settingsFile, text);
            return;
        }

        var (history, key) = target.Value;
        var parsed = TryParse(text);
        if (parsed is not null)
        {
            var found = FindSecrets(parsed);
            if (found.Count > 0)
            {
                throw new SettingsInvalidException(found.Select(path =>
                    $"The value of \"{path}\" looks like a token, a key or a password. Settings are versioned and must not hold secrets; keep the value in an environment variable or the workspace secret store.").ToList());
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(settingsFile))!);
        using var held = history.TryAcquireLock();
        var before = File.Exists(settingsFile) ? TryParse(File.ReadAllText(settingsFile)) : null;
        if (Enabled)
        {
            history.Guard(() => history.EnsureRepository());
        }

        File.WriteAllText(settingsFile, text);
        if (!Enabled)
        {
            return;
        }

        if (held is null)
        {
            history.Fail("the workspace lock was busy for too long");
            return;
        }

        var subject = message ?? $"settings({key}): {Describe(before, parsed)}";
        history.Guard(() => history.Commit(subject, key));
    }

    /// <summary>The top-level keys that differ between two settings objects, for a commit subject.</summary>
    public static string Describe(JsonObject? before, JsonObject? after)
    {
        if (before is null)
        {
            return "created";
        }

        if (after is null)
        {
            return "changed";
        }

        var changed = new List<string>();
        foreach (var (name, value) in after)
        {
            if (!before.TryGetPropertyValue(name, out var old) || !JsonNode.DeepEquals(old, value))
            {
                changed.Add(name);
            }
        }

        changed.AddRange(before.Select(p => p.Key).Where(name => !after.ContainsKey(name)));
        if (changed.Count == 0)
        {
            return "no changes";
        }

        return changed.Count <= MaxSubjectKeys
            ? string.Join(", ", changed)
            : string.Join(", ", changed.Take(MaxSubjectKeys)) + $" and {changed.Count - MaxSubjectKeys} more";
    }

    /// <summary>The paths (like <c>notifications.webhook</c>) of the string values that hold a secret. Key names are not judged, only values.</summary>
    public static IReadOnlyList<string> FindSecrets(JsonNode? node)
    {
        var found = new List<string>();
        Walk(node, string.Empty, found);
        return found;

        static void Walk(JsonNode? current, string path, List<string> found)
        {
            switch (current)
            {
                case JsonObject o:
                    foreach (var (name, value) in o)
                    {
                        Walk(value, path.Length == 0 ? name : path + "." + name, found);
                    }

                    break;
                case JsonArray a:
                    for (var i = 0; i < a.Count; i++)
                    {
                        Walk(a[i], $"{path}[{i}]", found);
                    }

                    break;
                case JsonValue v when v.TryGetValue<string>(out var text):
                    if (SecretRedactor.ContainsSecret(text))
                    {
                        found.Add(path.Length == 0 ? "(file)" : path);
                    }

                    break;
            }
        }
    }

    /// <summary>
    /// Makes the workspace a repository when it is not one yet: <c>git init</c>, <c>.gitignore</c>, and one commit
    /// <c>settings: initial import</c> of the settings that exist. Existing <c>.bak*</c> files stay untracked.
    /// Never throws; a failure is logged and shown by <see cref="Status"/>.
    /// </summary>
    public void EnsureAtStart()
    {
        try
        {
            if (!Enabled || !Directory.Exists(_root) || (Repository.IsValid(_root) && HasCommit()))
            {
                return;
            }

            using var held = TryAcquireLock();
            Guard(EnsureRepository);
        }
        catch (Exception ex)
        {
            Fail(ex.Message);
        }
    }

    /// <summary>Commits the move of a project folder as <c>settings: rename &lt;old&gt; to &lt;new&gt;</c>. Never throws.</summary>
    public void RecordRename(string oldKey, string newKey)
    {
        if (!Enabled)
        {
            return;
        }

        try
        {
            using var held = TryAcquireLock();
            Guard(() =>
            {
                EnsureRepository();
                using var repo = new Repository(_root);
                var prefix = $"projects/{oldKey}/";
                foreach (var entry in repo.Index.Where(e => e.Path.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                {
                    repo.Index.Remove(entry.Path);
                }

                repo.Index.Write();
                StageProject(repo, newKey);
                CommitStaged(repo, $"settings: rename {oldKey} to {newKey}");
            });
        }
        catch (Exception ex)
        {
            Fail(ex.Message);
        }
    }

    /// <summary>Whether the settings are versioned: a repository with a commit and no failed commit on record.</summary>
    public SettingsHistoryStatus Status()
    {
        var errorFile = Path.Combine(_root, ErrorFileName);
        if (File.Exists(errorFile))
        {
            return new SettingsHistoryStatus(false, File.ReadAllText(errorFile).Trim());
        }

        return Repository.IsValid(_root) && HasCommit()
            ? new SettingsHistoryStatus(true, null)
            : new SettingsHistoryStatus(false, "the workspace folder is not a git repository yet; it becomes one on the next settings save or the next start");
    }

    /// <summary>The commits of one project's <c>autopilot.json</c> (following a rename of its folder), or of all settings when <paramref name="key"/> is null. Newest first.</summary>
    public IReadOnlyList<SettingsCommit> List(string? key, int limit)
    {
        if (!Repository.IsValid(_root))
        {
            return [];
        }

        using var repo = new Repository(_root);
        if (repo.Head.Tip is null)
        {
            return [];
        }

        var commits = key is null
            ? repo.Commits.Take(limit).ToList()
            : FileCommits(repo, key).Take(limit).Select(e => e.Commit).ToList();
        return commits.Select(ToCommit).ToList();
    }

    /// <summary>The commit that <paramref name="reference"/> (a full or short hash) names, or null.</summary>
    public SettingsCommit? Find(string reference)
    {
        if (!Repository.IsValid(_root) || string.IsNullOrWhiteSpace(reference))
        {
            return null;
        }

        using var repo = new Repository(_root);
        return repo.Lookup<Commit>(reference.Trim()) is { } commit ? ToCommit(commit) : null;
    }

    /// <summary>The text of a project's <c>autopilot.json</c> as it was in a commit; null when the commit did not have it.</summary>
    public string? ReadSettingsAt(string reference, string key)
    {
        using var repo = new Repository(_root);
        if (repo.Lookup<Commit>(reference.Trim()) is not { } commit)
        {
            return null;
        }

        var path = PathAt(repo, commit, key);
        return path is not null && commit[path]?.Target is Blob blob ? blob.GetContentText(new UTF8Encoding(false)) : null;
    }

    /// <summary>A unified diff from <paramref name="oldText"/> to <paramref name="newText"/> of one file; empty when they are equal.</summary>
    public string DiffText(string oldText, string newText)
    {
        using var repo = new Repository(_root);
        Blob Blob(string text) => repo.ObjectDatabase.CreateBlob(new MemoryStream(new UTF8Encoding(false).GetBytes(text)));
        var changes = repo.Diff.Compare(Blob(oldText), Blob(newText));
        return Tidy(changes.Patch);
    }

    /// <summary>What a commit changed in a project's settings file, as a unified diff.</summary>
    public string DiffOfCommit(string reference, string key)
    {
        using var repo = new Repository(_root);
        if (repo.Lookup<Commit>(reference.Trim()) is not { } commit)
        {
            return string.Empty;
        }

        var path = PathAt(repo, commit, key) ?? SettingsPath(key);
        var parent = commit.Parents.FirstOrDefault();
        var patch = repo.Diff.Compare<Patch>(parent?.Tree, commit.Tree, [path]);
        return Tidy(patch.Content);
    }

    private static string Tidy(string patch) =>
        string.Join('\n', patch.Replace("\r\n", "\n").Split('\n').Where(l => !l.StartsWith("diff --git", StringComparison.Ordinal) && !l.StartsWith("index ", StringComparison.Ordinal))).TrimEnd();

    private static SettingsCommit ToCommit(Commit c) =>
        new(c.Sha, c.Sha[..7], c.Author.When, c.MessageShort);

    private static string SettingsPath(string key) => $"projects/{key}/{SettingsFileName}";

    // The commits that changed a project's settings file, newest first, with the file's path in each: the walk
    // follows a rename of the project folder (like git log --follow) along the first parents.
    private static IEnumerable<(Commit Commit, string Path)> FileCommits(Repository repo, string key)
    {
        var path = SettingsPath(key);
        var options = new LibGit2Sharp.CompareOptions { Similarity = SimilarityOptions.Renames };
        foreach (var commit in repo.Commits)
        {
            var parent = commit.Parents.FirstOrDefault();
            var changes = repo.Diff.Compare<TreeChanges>(parent?.Tree, commit.Tree, options);
            var change = changes.FirstOrDefault(c => c.Path == path);
            if (change is null)
            {
                continue;
            }

            yield return (commit, path);
            if (change.Status == ChangeKind.Renamed)
            {
                path = change.OldPath;
            }
        }
    }

    // The path of the project's settings file in a commit: its folder may have had another name then.
    private static string? PathAt(Repository repo, Commit commit, string key)
    {
        var current = SettingsPath(key);
        if (commit[current] is not null)
        {
            return current;
        }

        foreach (var (found, path) in FileCommits(repo, key))
        {
            if (found.Sha == commit.Sha || repo.ObjectDatabase.FindMergeBase(found, commit)?.Sha == found.Sha)
            {
                return path;
            }
        }

        return null;
    }

    private bool HasCommit()
    {
        try
        {
            using var repo = new Repository(_root);
            return repo.Head.Tip is not null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void EnsureRepository()
    {
        if (!Repository.IsValid(_root))
        {
            Repository.Init(_root);
        }

        var ignore = Path.Combine(_root, ".gitignore");
        if (!File.Exists(ignore))
        {
            File.WriteAllText(ignore, GitIgnoreText());
        }

        using var repo = new Repository(_root);
        if (repo.Head.Tip is not null)
        {
            return;
        }

        var projects = Path.Combine(_root, "projects");
        if (Directory.Exists(projects))
        {
            foreach (var folder in Directory.EnumerateDirectories(projects))
            {
                StageProject(repo, Path.GetFileName(folder));
            }
        }

        CommitStaged(repo, InitialImportMessage, allowEmpty: true);
    }

    private static string GitIgnoreText() =>
        "# Written by Autopilot: this folder versions the project settings only (docs/adr/0098)." + Environment.NewLine
        + string.Join(Environment.NewLine, IgnoredPatterns) + Environment.NewLine;

    private void Commit(string subject, string key)
    {
        using var repo = new Repository(_root);
        StageProject(repo, key);
        CommitStaged(repo, subject);
    }

    private static void StageProject(Repository repo, string key)
    {
        var root = repo.Info.WorkingDirectory;
        foreach (var name in TrackedProjectFiles)
        {
            var relative = $"projects/{key}/{name}";
            if (File.Exists(Path.Combine(root, relative)))
            {
                Retry(() => Commands.Stage(repo, relative));
            }
            else if (repo.Index[relative] is not null)
            {
                Retry(() => Commands.Remove(repo, relative, removeFromWorkingDirectory: false));
            }
        }
    }

    private void CommitStaged(Repository repo, string subject, bool allowEmpty = false)
    {
        var head = repo.Head.Tip;
        if (!allowEmpty && head is not null && !repo.Diff.Compare<TreeChanges>(head.Tree, DiffTargets.Index).Any())
        {
            return;
        }

        var now = TimeProvider.System.GetLocalNow();
        var signature = repo.Config.BuildSignature(now) ?? new Signature("Autopilot", "autopilot@localhost", now);
        Retry(() => repo.Commit(subject, signature, signature, new CommitOptions { AllowEmptyCommit = allowEmpty }));
        ClearError();
    }

    // A busy index.lock (another process is committing) is waited out briefly, not a failure.
    private static void Retry(Action action)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when (IsLockBusy(ex) && started.Elapsed < IndexLockWait)
            {
                Thread.Sleep(50);
            }
        }
    }

    private static bool IsLockBusy(Exception ex) =>
        ex is LockedFileException || (ex is LibGit2SharpException && ex.Message.Contains("lock", StringComparison.OrdinalIgnoreCase));

    private IDisposable? TryAcquireLock()
    {
        try
        {
            Directory.CreateDirectory(_root);
        }
        catch (Exception)
        {
            return null;
        }

        var path = Path.Combine(_root, LockFileName);
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (IOException) when (started.Elapsed < LockWait)
            {
                Thread.Sleep(25);
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    // A failure of the history never fails the save.
    private void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Fail(ex.Message);
        }
    }

    private void Fail(string reason)
    {
        var text = $"workspace settings are not versioned: {reason}";
        (Log ?? (m => Console.Error.WriteLine("Autopilot: " + m)))(text);
        try
        {
            File.WriteAllText(Path.Combine(_root, ErrorFileName), reason + Environment.NewLine);
        }
        catch (Exception)
        {
            // The log line above is all that is left.
        }
    }

    private void ClearError()
    {
        try
        {
            File.Delete(Path.Combine(_root, ErrorFileName));
        }
        catch (Exception)
        {
            // Not worth failing for.
        }
    }

    private static JsonObject? TryParse(string text)
    {
        try
        {
            return JsonNode.Parse(text, null, Lenient) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Formats a commit time for a person.</summary>
    public static string Format(SettingsCommit c) =>
        $"{c.ShortHash}  {c.When.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}  {c.Message}";
}
