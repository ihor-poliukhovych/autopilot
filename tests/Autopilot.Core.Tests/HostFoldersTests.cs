using Autopilot.TestSupport;

namespace Autopilot.Core.Tests;

public sealed class HostFoldersTests : IDisposable
{
    private readonly string _parent = Path.Combine(Path.GetTempPath(), "autopilot-tests", "hostfolders-" + Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        if (Directory.Exists(_parent))
        {
            foreach (var file in Directory.EnumerateFiles(_parent, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_parent, recursive: true);
        }
    }

    private string Folder(string name)
    {
        var path = Path.Combine(_parent, name);
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public async Task A_repository_copied_from_a_template_equals_one_built_step_by_step()
    {
        var files = new Dictionary<string, string> { ["README.md"] = "hello\n", ["src/a.txt"] = "a\n" };

        // Built step by step, the way every test used to do it.
        var stepRepo = Folder("step/repo");
        var stepRemote = Folder("step/remote.git");
        await RepoTemplates.GitAsync(stepRepo, "init", "--quiet", "-b", "main");
        await RepoTemplates.GitAsync(stepRepo, "config", "core.longpaths", "true");
        await RepoTemplates.GitAsync(stepRepo, "config", "user.name", "Autopilot Tests");
        await RepoTemplates.GitAsync(stepRepo, "config", "user.email", "tests@localhost");
        Directory.CreateDirectory(Path.Combine(stepRepo, "src"));
        File.WriteAllText(Path.Combine(stepRepo, "README.md"), "hello\n");
        File.WriteAllText(Path.Combine(stepRepo, "src", "a.txt"), "a\n");
        await RepoTemplates.GitAsync(stepRepo, "add", "--all");
        await RepoTemplates.GitAsync(stepRepo, "commit", "--quiet", "-m", "initial");
        await RepoTemplates.GitAsync(stepRemote, "init", "--quiet", "--bare", "-b", "main");
        await RepoTemplates.GitAsync(stepRepo, "remote", "add", "origin", stepRemote);
        await RepoTemplates.GitAsync(stepRepo, "push", "--quiet", "-u", "origin", "main");

        // Copied from a template.
        var template = await RepoTemplates.GetAsync(files, new RepoTemplateOptions(BareRemote: true));
        var copyRepo = Path.Combine(_parent, "copy", "repo");
        var copyRemote = Path.Combine(_parent, "copy", "remote.git");
        RepoTemplates.Copy(template, copyRepo, copyRemote);

        async Task<string> Read(string folder, params string[] args) => (await RepoTemplates.GitAsync(folder, args)).Trim();

        Assert.Equal(await Read(stepRepo, "rev-parse", "--abbrev-ref", "HEAD"), await Read(copyRepo, "rev-parse", "--abbrev-ref", "HEAD"));
        Assert.Equal(await Read(stepRepo, "rev-parse", "HEAD^{tree}"), await Read(copyRepo, "rev-parse", "HEAD^{tree}"));
        foreach (var name in new[] { "user.name", "user.email", "core.longpaths" })
        {
            Assert.Equal(await Read(stepRepo, "config", "--local", "--get", name), await Read(copyRepo, "config", "--local", "--get", name));
        }

        // The copy's origin is its own remote, not the template's, and holds the same branch head.
        Assert.Equal(copyRemote, await Read(copyRepo, "remote", "get-url", "origin"));
        Assert.Equal(await Read(stepRepo, "remote"), await Read(copyRepo, "remote"));
        Assert.Equal(await Read(stepRemote, "rev-parse", "main^{tree}"), await Read(copyRemote, "rev-parse", "main^{tree}"));
        Assert.Equal(await Read(copyRepo, "rev-parse", "HEAD"), await Read(copyRemote, "rev-parse", "main"));
        Assert.NotEqual(RepoTemplates.RemoteOf(template), copyRemote);
        Assert.Equal(string.Empty, await Read(copyRepo, "status", "--porcelain"));
    }

    [Fact]
    public void Only_folders_of_ended_hosts_with_the_prefix_are_deleted_read_only_files_included()
    {
        var ended = Folder("templates-111-aaaaaaaa");
        var readOnly = Path.Combine(ended, "objects", "pack");
        Directory.CreateDirectory(readOnly);
        File.WriteAllText(Path.Combine(readOnly, "x.pack"), "x");
        File.SetAttributes(Path.Combine(readOnly, "x.pack"), FileAttributes.ReadOnly);
        var running = Folder("templates-222-bbbbbbbb");
        var noProcessId = Folder("templates-273e6854a8d1");
        var otherPrefix = Folder("autopilot-tasks-111-cccccccc");

        var deleted = HostFolders.DeleteEnded(_parent, "templates-", processId => processId == 222);

        Assert.Equal(1, deleted);
        Assert.False(Directory.Exists(ended));
        Assert.True(Directory.Exists(running));
        Assert.True(Directory.Exists(noProcessId));
        Assert.True(Directory.Exists(otherPrefix));
    }

    [Fact]
    public void A_new_name_carries_this_process_id_and_a_missing_parent_deletes_nothing()
    {
        Assert.StartsWith($"templates-{Environment.ProcessId}-", HostFolders.NewName("templates-"), StringComparison.Ordinal);
        Assert.Equal(0, HostFolders.DeleteEnded(Path.Combine(_parent, "missing"), "templates-"));
    }
}
