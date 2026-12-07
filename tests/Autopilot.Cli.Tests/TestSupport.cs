using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Git;
using Autopilot.Core.Process;

namespace Autopilot.Cli.Tests;

/// <summary>A temporary folder that is deleted (with read-only git objects) on dispose.</summary>
public sealed class TempFolder : IDisposable
{
    public TempFolder()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string Combine(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    public string Write(string relativePath, string content)
    {
        var full = Combine(relativePath.Split('/'));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    public void Dispose() => DeleteDirectory(Path);

    public static void DeleteDirectory(string path)
    {
        // A pooled connection keeps autopilot.db open, and Windows does not delete an open file.
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
                if (!Directory.Exists(path))
                {
                    return;
                }

                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // pause-allowed: retry while a temporary folder is deleted
                Thread.Sleep(200 * attempt);
            }
        }
    }
}

/// <summary>A temporary git repository with a main branch and one commit.</summary>
public sealed class TestRepo : IDisposable
{
    private readonly TempFolder _folder = new();

    private TestRepo()
    {
        Root = _folder.Combine("repo");
        WorktreeRoot = _folder.Combine("worktrees");
        Directory.CreateDirectory(Root);
        Git = new GitClient(Root);
    }

    public string Root { get; }

    /// <summary>Folder for worktrees, outside the repository, deleted with it.</summary>
    public string WorktreeRoot { get; }

    public GitClient Git { get; }

    /// <summary>
    /// A repository with these files in one commit. The first request for a set of files builds it with git into a
    /// template folder; every request copies that folder, so a test starts no git process to get its repository
    /// (docs/TESTING.md, "Real processes").
    /// </summary>
    public static async Task<TestRepo> CreateAsync(IReadOnlyDictionary<string, string>? files = null)
    {
        var template = await RepoTemplates.GetAsync(files ?? new Dictionary<string, string> { ["README.md"] = "hello\n" });
        var repo = new TestRepo();
        RepoTemplates.CopyFolder(template, repo.Root);
        return repo;
    }

    /// <summary>Runs git init, config and the first commit in <paramref name="root"/>, as a test repository needs.</summary>
    internal static async Task InitializeAsync(string root, IReadOnlyDictionary<string, string> files)
    {
        var init = await ProcessRunner.RunAsync("git", ["init", "--quiet", "-b", "main"], root);
        Assert.True(init.Succeeded, init.Output);
        await GitAsync(root, "config", "core.longpaths", "true");

        // A build machine has no global git identity: every commit a test makes in this repository needs one.
        await GitAsync(root, "config", "user.name", "Autopilot Tests");
        await GitAsync(root, "config", "user.email", "tests@localhost");
        foreach (var (path, content) in files)
        {
            var full = Path.Combine([root, .. path.Split('/')]);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }

        await new GitClient(root).CommitAllAsync(root, "initial");
    }

    private static async Task GitAsync(string root, params string[] arguments)
    {
        var result = await ProcessRunner.RunAsync("git", arguments, root);
        Assert.True(result.Succeeded, result.Output);
    }

    public string Write(string relativePath, string content)
    {
        var full = Path.Combine([Root, .. relativePath.Split('/')]);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    public async Task<string> GitAsync(params string[] arguments)
    {
        var result = await ProcessRunner.RunAsync("git", arguments, Root);
        Assert.True(result.Succeeded, result.Output);
        return result.StandardOutput;
    }

    public void Dispose()
    {
        // Worktrees live inside the temp folder, so deleting it removes them; prune is not needed after that.
        _folder.Dispose();
    }
}

/// <summary>
/// Test repositories built once per test host, one for each set of files, and copied for each test. The next test
/// host deletes the folder once this one has ended (<see cref="Autopilot.TestSupport.HostFolders"/>).
/// </summary>
internal static class RepoTemplates
{
    private const string Prefix = "templates-";

    private static readonly string Parent = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "autopilot-tests");

    private static readonly string Root = System.IO.Path.Combine(Parent, Autopilot.TestSupport.HostFolders.NewName(Prefix));

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<string>>> Built = new();

    static RepoTemplates() => Autopilot.TestSupport.HostFolders.DeleteEnded(Parent, Prefix);

    /// <summary>The template folder for these files, built on the first request.</summary>
    public static async Task<string> GetAsync(IReadOnlyDictionary<string, string> files)
    {
        var key = Key(files);
        var lazy = Built.GetOrAdd(key, k => new Lazy<Task<string>>(() => BuildAsync(k, files)));
        try
        {
            return await lazy.Value;
        }
        catch
        {
            // A failed build is not kept: the next test builds it again and reports its own failure.
            Built.TryRemove(new KeyValuePair<string, Lazy<Task<string>>>(key, lazy));
            throw;
        }
    }

    /// <summary>Copies a folder with its hidden and read-only files.</summary>
    public static void CopyFolder(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(System.IO.Path.Combine(target, System.IO.Path.GetRelativePath(source, directory)));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, System.IO.Path.Combine(target, System.IO.Path.GetRelativePath(source, file)));
        }
    }

    private static async Task<string> BuildAsync(string key, IReadOnlyDictionary<string, string> files)
    {
        var folder = System.IO.Path.Combine(Root, key);
        TempFolder.DeleteDirectory(folder);
        Directory.CreateDirectory(folder);
        await TestRepo.InitializeAsync(folder, files);
        return folder;
    }

    private static string Key(IReadOnlyDictionary<string, string> files)
    {
        var text = new System.Text.StringBuilder();
        foreach (var (path, content) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            text.Append(path).Append('\0').Append(content).Append('\0');
        }

        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString()));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }
}

/// <summary>An agent runner that answers from a script instead of starting Claude Code.</summary>
public sealed class FakeAgentRunner(Func<AgentRunRequest, int, AgentRunResult> respond) : IAgentRunner
{
    private readonly List<AgentRunRequest> _requests = [];

    public IReadOnlyList<AgentRunRequest> Requests => _requests;

    public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct)
    {
        int callsForRole;
        lock (_requests)
        {
            _requests.Add(request);
            callsForRole = _requests.Count(r => r.Role == request.Role);
        }

        return Task.FromResult(respond(request, callsForRole));
    }

    public static AgentRunResult Answer(object structured) => new(
        true,
        "done",
        JsonSerializer.SerializeToElement(structured),
        3,
        new TokenUsage(100, 50, 10, 5),
        TimeSpan.FromSeconds(2),
        "test-model",
        null);
}

public static class Shell
{
    /// <summary>A shell command that prints a file's text.</summary>
    public static string PrintFile(string relativePath) =>
        OperatingSystem.IsWindows() ? $"type {relativePath.Replace('/', '\\')}" : $"cat {relativePath}";
}
