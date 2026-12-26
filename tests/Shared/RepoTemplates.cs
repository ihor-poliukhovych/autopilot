using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Autopilot.Core.Git;
using Autopilot.Core.Process;

namespace Autopilot.TestSupport;

/// <summary>How a template repository is made: the same steps every test used to run by itself.</summary>
/// <param name="Branch">The branch of the one commit.</param>
/// <param name="UserName">The local <c>user.name</c>.</param>
/// <param name="UserEmail">The local <c>user.email</c>.</param>
/// <param name="LongPaths">Whether <c>core.longpaths</c> is set to true.</param>
/// <param name="ExtraConfig">More local config, for example <c>core.autocrlf</c> to <c>false</c>.</param>
/// <param name="BareRemote">Whether a bare repository is added as the remote <c>origin</c> and the branch pushed to it.</param>
/// <param name="CommitMessage">The message of the one commit.</param>
public sealed record RepoTemplateOptions(
    string Branch = "main",
    string UserName = "Autopilot Tests",
    string UserEmail = "tests@localhost",
    bool LongPaths = true,
    IReadOnlyDictionary<string, string>? ExtraConfig = null,
    bool BareRemote = false,
    string CommitMessage = "initial");

/// <summary>
/// Test repositories built once per test host, one for each set of files and options, and copied for each test. A test
/// starts no git process to get its repository (docs/TESTING.md, "Real processes"). The next test host deletes the
/// folder once this one has ended (<see cref="HostFolders"/>). A test writes only to its copy, never to the template.
/// </summary>
public static class RepoTemplates
{
    private const string Prefix = "templates-";

    private static readonly string Parent = Path.Combine(Path.GetTempPath(), "autopilot-tests");

    private static readonly string Root = Path.Combine(Parent, HostFolders.NewName(Prefix));

    private static readonly ConcurrentDictionary<string, Lazy<Task<string>>> Built = new();

    static RepoTemplates() => HostFolders.DeleteEnded(Parent, Prefix);

    /// <summary>The template repository folder for these files, built on the first request.</summary>
    public static Task<string> GetAsync(IReadOnlyDictionary<string, string> files, RepoTemplateOptions? options = null)
    {
        options ??= new RepoTemplateOptions();
        return GetAsync(Key(files, options), folder => BuildAsync(folder, files, options));
    }

    /// <summary>The template repository folder for a key, made by <paramref name="build"/> on the first request.</summary>
    public static async Task<string> GetAsync(string key, Func<string, Task> build)
    {
        var lazy = Built.GetOrAdd(key, k => new Lazy<Task<string>>(() => MakeAsync(k, build)));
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

    /// <summary>
    /// Copies a template into <paramref name="target"/>. A template with a bare remote needs <paramref name="remoteTarget"/>:
    /// the remote is copied there and the copy's <c>origin</c> points at it.
    /// </summary>
    public static void Copy(string template, string target, string? remoteTarget = null)
    {
        CopyFolder(template, target);
        var remote = RemoteOf(template);
        if (remoteTarget is null)
        {
            return;
        }

        CopyFolder(remote, remoteTarget);
        var config = Path.Combine(target, ".git", "config");
        var text = File.ReadAllText(config);

        // Git may write the path as given, with forward slashes, or with doubled backslashes.
        foreach (var form in new Func<string, string>[] { p => p, p => p.Replace('\\', '/'), p => p.Replace("\\", "\\\\", StringComparison.Ordinal) })
        {
            text = text.Replace(form(remote), form(remoteTarget), StringComparison.Ordinal);
        }

        File.WriteAllText(config, text);
    }

    /// <summary>The bare remote that belongs to a template made with <see cref="RepoTemplateOptions.BareRemote"/>.</summary>
    public static string RemoteOf(string template) => Path.Combine(Path.GetDirectoryName(template)!, "remote.git");

    /// <summary>Copies a folder with its hidden and read-only files.</summary>
    public static void CopyFolder(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, directory)));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, Path.Combine(target, Path.GetRelativePath(source, file)), overwrite: true);
        }
    }

    /// <summary>Runs git in a folder and fails the test with git's output when it fails.</summary>
    public static async Task<string> GitAsync(string folder, params string[] arguments)
    {
        var result = await ProcessRunner.RunAsync("git", arguments, folder);
        Assert.True(result.Succeeded, result.Output);
        return result.StandardOutput;
    }

    private static async Task<string> MakeAsync(string key, Func<string, Task> build)
    {
        var folder = Path.Combine(Root, key, "repo");
        Directory.CreateDirectory(folder);
        await build(folder);
        return folder;
    }

    private static async Task BuildAsync(string folder, IReadOnlyDictionary<string, string> files, RepoTemplateOptions options)
    {
        await GitAsync(folder, "init", "--quiet", "-b", options.Branch);
        if (options.LongPaths)
        {
            await GitAsync(folder, "config", "core.longpaths", "true");
        }

        foreach (var (name, value) in options.ExtraConfig ?? new Dictionary<string, string>())
        {
            await GitAsync(folder, "config", name, value);
        }

        // A build machine has no global git identity: every commit a test makes in this repository needs one.
        await GitAsync(folder, "config", "user.name", options.UserName);
        await GitAsync(folder, "config", "user.email", options.UserEmail);
        foreach (var (path, content) in files)
        {
            var full = Path.Combine([folder, .. path.Split('/')]);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }

        await new GitClient(folder).CommitAllAsync(folder, options.CommitMessage);
        if (options.BareRemote)
        {
            var remote = RemoteOf(folder);
            Directory.CreateDirectory(remote);
            await GitAsync(remote, "init", "--quiet", "--bare", "-b", options.Branch);
            await GitAsync(folder, "remote", "add", "origin", remote);
            await GitAsync(folder, "push", "--quiet", "-u", "origin", options.Branch);
        }
    }

    private static string Key(IReadOnlyDictionary<string, string> files, RepoTemplateOptions options)
    {
        var text = new StringBuilder();
        text.Append(options.Branch).Append('\0').Append(options.UserName).Append('\0').Append(options.UserEmail).Append('\0')
            .Append(options.LongPaths).Append('\0').Append(options.BareRemote).Append('\0').Append(options.CommitMessage).Append('\0');
        foreach (var (name, value) in (options.ExtraConfig ?? new Dictionary<string, string>()).OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            text.Append(name).Append('=').Append(value).Append('\0');
        }

        foreach (var (path, content) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            text.Append(path).Append('\0').Append(content).Append('\0');
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }
}
