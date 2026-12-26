using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Prompts;

namespace Autopilot.Core.Tests.Knowledge;

/// <summary>ADR 0274: the knowledge folder a person sets as kb.folder. Always a temporary folder, never a real one.</summary>
public sealed class FolderKnowledgeTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly string _folder;

    public FolderKnowledgeTests()
    {
        _folder = Path.Combine(_base, "notes");
        Write("rules/shared.md", "---\ntitle: Shared\nkind: rule\nalways: true\n---\nFolder shared rule.");
        Write("plain.md", "Just text without a kind.");
        Write("zero.md", string.Empty);
        Write("blank.md", "  \n\t\r\n");
        Write("only-front.md", "---\ntitle: Front only\nkind: rule\n---\n");
        Write("ignored.txt", "not markdown");
        Directory.CreateDirectory(Path.Combine(_folder, "later", "deeper"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_base, true); } catch (IOException) { }
    }

    private void Write(string rel, string text)
    {
        var file = Path.Combine(_folder, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    private static KbEntry Project(string rel, string body) =>
        new() { Path = $"docs/knowledge/{rel}", Title = rel, Kind = "rule", Always = true, Body = body };

    private static IEnumerable<FolderNode> All(IEnumerable<FolderNode> nodes) => nodes.SelectMany(n => new[] { n }.Concat(All(n.Children)));

    private static FolderNode Find(IEnumerable<FolderNode> nodes, string path) => All(nodes).Single(n => n.Path == path);

    [Fact]
    public void Lists_empty_files_and_empty_folders_but_gives_only_non_empty_entries_to_agents()
    {
        var result = FolderKnowledge.Load(_folder);

        Assert.Null(result.Warning);
        Assert.True(result.Exists);
        // A file with only front matter is not empty.
        Assert.Equal(["folder/only-front.md", "folder/plain.md", "folder/rules/shared.md"], result.Entries.Select(e => e.Path).Order(StringComparer.Ordinal));
        Assert.Equal("note", result.Entries.Single(e => e.Path == "folder/plain.md").Kind);
        Assert.Equal(12, result.Hash.Length);
        Assert.Equal(5, result.Count); // every .md file: plain, zero, blank, only-front, rules/shared

        Assert.True(Find(result.Nodes, "folder/zero.md").Empty);
        Assert.Equal(0, Find(result.Nodes, "folder/zero.md").Size);
        Assert.True(Find(result.Nodes, "folder/blank.md").Empty);
        Assert.False(Find(result.Nodes, "folder/only-front.md").Empty);
        Assert.Equal("zero.md", Find(result.Nodes, "folder/zero.md").Name);
        Assert.True(Find(result.Nodes, "folder/later").Empty);
        Assert.True(Find(result.Nodes, "folder/later/deeper").Empty);
        Assert.False(Find(result.Nodes, "folder/rules").Empty);
        Assert.DoesNotContain(All(result.Nodes), n => n.Name == "ignored.txt");
    }

    [Fact]
    public void A_folder_with_only_empty_files_is_shown_without_a_warning_and_has_no_hash()
    {
        var only = Path.Combine(_base, "only-empty");
        Directory.CreateDirectory(Path.Combine(only, "sub"));
        File.WriteAllText(Path.Combine(only, "a.md"), string.Empty);
        File.WriteAllText(Path.Combine(only, "sub", "b.md"), " ");

        var result = FolderKnowledge.Load(only);

        Assert.True(result.Exists);
        Assert.Null(result.Warning);
        Assert.Empty(result.Entries);
        Assert.Equal(string.Empty, result.Hash);
        Assert.Equal(2, result.Count);
        Assert.Equal(2, result.Nodes.Count);
    }

    [Fact]
    public void A_file_added_on_disk_shows_on_the_next_load()
    {
        Assert.DoesNotContain(FolderKnowledge.Load(_folder).Entries, e => e.Path == "folder/new.md");
        var before = FolderKnowledge.Load(_folder).Hash;

        Write("new.md", "Filled in later.");
        Write("zero.md", "Now it has text.");
        var after = FolderKnowledge.Load(_folder);

        Assert.Contains(after.Entries, e => e.Path == "folder/new.md");
        Assert.Contains(after.Entries, e => e.Path == "folder/zero.md");
        Assert.NotEqual(before, after.Hash);
    }

    [Fact]
    public void A_missing_or_unset_folder_never_throws_and_a_missing_one_warns()
    {
        var missing = FolderKnowledge.Load(Path.Combine(_base, "nope"));
        Assert.False(missing.Exists);
        Assert.Empty(missing.Entries);
        Assert.Contains("was not found", missing.Warning);

        Assert.Null(FolderKnowledge.Load(null).Warning);
        Assert.Null(FolderKnowledge.Load("  ").Path);
        Assert.NotNull(FolderKnowledge.Load(_folder + "\0bad").Warning);
    }

    [Fact]
    public void A_link_is_skipped_and_an_unreadable_file_is_named_in_the_warning()
    {
        var target = Path.Combine(_base, "elsewhere");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "x.md"), "linked text");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_folder, "link"), target);
            var linked = Path.Combine(_base, "linkroot");
            Directory.CreateSymbolicLink(linked, _folder);

            Assert.DoesNotContain(FolderKnowledge.Load(_folder).Entries, e => e.Path.StartsWith("folder/link/", StringComparison.Ordinal));
            Assert.Contains("is a link", FolderKnowledge.Load(linked).Warning);
            Assert.Empty(FolderKnowledge.Load(linked).Entries);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            // No right to make links on this computer: the link rule is the scanner's, which has its own tests.
        }

        using var held = new FileStream(Path.Combine(_folder, "plain.md"), FileMode.Open, FileAccess.Read, FileShare.None);
        var result = FolderKnowledge.Load(_folder);
        if (OperatingSystem.IsWindows())
        {
            Assert.Contains("plain.md", result.Warning);
            Assert.DoesNotContain(result.Entries, e => e.Path == "folder/plain.md");
            Assert.Contains(result.Entries, e => e.Path == "folder/rules/shared.md");
        }
    }

    [Fact]
    public void A_folder_entry_overrides_a_home_entry_and_a_project_entry_overrides_a_folder_entry()
    {
        var project = new List<KbEntry> { Project("rules/shared.md", "Project shared rule.") };
        var folder = FolderKnowledge.Load(_folder).Entries;
        var home = new List<KbEntry> { new() { Path = "home/plain.md", Title = "Home plain", Kind = "rule", Always = true, Body = "Home plain." } };

        var all = new List<KbEntry>(project);
        all.AddRange(FolderKnowledge.Overlay(all, folder));
        all.AddRange(HomeKnowledge.Overlay(all, home));

        Assert.DoesNotContain(all, e => e.Path == "folder/rules/shared.md");
        Assert.Contains(all, e => e.Path == "folder/plain.md");
        Assert.DoesNotContain(all, e => e.Path == "home/plain.md");
        Assert.Equal("docs/knowledge/rules/shared.md", all[0].Path);
    }

    [Fact]
    public void A_non_empty_entry_reaches_the_prompt_under_its_own_heading_and_an_empty_one_never_does()
    {
        var loaded = FolderKnowledge.Load(_folder);
        var prompt = KbPromptSection.Render(loaded.Entries, AgentRole.Implementer);

        Assert.Contains($"{KbPromptSection.FolderHeading} (content hash {loaded.Hash})", prompt);
        Assert.Contains("Folder shared rule.", prompt);
        Assert.DoesNotContain("zero.md", prompt);
        Assert.DoesNotContain("blank.md", prompt);

        var none = new FolderKnowledgeResult(_folder, true, [], string.Empty, null, [], 0);
        Assert.Equal(string.Empty, KbPromptSection.Render(none.Entries, AgentRole.Implementer));
    }

    [Fact]
    public void The_token_budget_counts_project_entries_first_then_the_folder()
    {
        var big = new string('x', KbPromptSection.TokenBudget * 4 - 8);
        var project = new List<KbEntry> { Project("rules/big.md", big) };
        var all = project.Concat(FolderKnowledge.Overlay(project, FolderKnowledge.Load(_folder).Entries)).ToList();

        var chosen = KbPromptSection.Choose(all, AgentRole.Implementer).Items.Select(i => i.Entry.Path).ToList();

        Assert.Contains("docs/knowledge/rules/big.md", chosen);
        Assert.DoesNotContain(chosen, p => p.StartsWith("folder/", StringComparison.Ordinal));
    }

    [Fact]
    public void The_setting_is_checked_and_survives_a_settings_save()
    {
        var home = HomeKnowledge.Folder;
        Assert.Null(FolderKnowledge.Problem(null));
        Assert.Null(FolderKnowledge.Problem("   "));
        Assert.Null(FolderKnowledge.Problem(Path.Combine(_base, "does-not-exist"), Path.Combine(_base, "repo")));
        Assert.Contains("full path", FolderKnowledge.Problem("notes/relative"));
        Assert.NotNull(FolderKnowledge.Problem(Path.GetPathRoot(_base)));
        Assert.NotNull(FolderKnowledge.Problem(Path.Combine(_base, "repo", "docs"), Path.Combine(_base, "repo")));
        Assert.NotNull(FolderKnowledge.Problem(Path.Combine(_base, "repo"), Path.Combine(_base, "repo")));
        Assert.Null(FolderKnowledge.Problem(Path.Combine(_base, "repo2"), Path.Combine(_base, "repo")));
        Assert.NotNull(FolderKnowledge.Problem(Path.Combine(home, "knowledge")));

        Assert.DoesNotContain(ConfigLoader.Validate(new AutopilotConfig()), p => p.StartsWith("kb.folder", StringComparison.Ordinal));
        Assert.Contains(ConfigLoader.Validate(new AutopilotConfig { Kb = new KbConfig { Folder = "relative/path" } }), p => p.StartsWith("kb.folder", StringComparison.Ordinal));

        var file = Path.Combine(_base, "cfg", "autopilot.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        ConfigLoader.SaveFile(new AutopilotConfig { Kb = new KbConfig { Folder = _folder } }, file);
        Assert.Contains("\"folder\"", File.ReadAllText(file));
        ConfigLoader.SaveFile(new AutopilotConfig(), file);
        Assert.DoesNotContain("\"folder\"", File.ReadAllText(file));
    }

    [Theory]
    [InlineData(@"\\server\share")]
    [InlineData("//server/share")]
    [InlineData(@"\/server\share")]
    [InlineData(@"\\?\UNC\server\share")]
    [InlineData(@"\\?\C:\notes")]
    [InlineData(@"\\.\PhysicalDrive0")]
    [InlineData(@"\??\UNC\server\share")]
    [InlineData(@"  \\server\share\notes  ")]
    public void A_network_or_device_path_is_refused_from_its_text_alone(string path)
    {
        Assert.Equal(FolderKnowledge.NetworkPathMessage, FolderKnowledge.Problem(path));
        Assert.Contains(ConfigLoader.Validate(new AutopilotConfig { Kb = new KbConfig { Folder = path } }), p => p == $"kb.folder: {FolderKnowledge.NetworkPathMessage}");

        // "Skipped" and not "was not found": Load answered before it asked the file system about the folder.
        var loaded = FolderKnowledge.Load(path);
        Assert.Contains("was skipped", loaded.Warning);
        Assert.Empty(loaded.Entries);
        Assert.Null(FolderKnowledge.ResolveFile(path, "folder/a.md", out _));
    }

    [Fact]
    public void A_folder_that_contains_the_repository_the_home_the_data_folder_or_the_worktrees_is_refused()
    {
        var repo = Path.Combine(_base, "code", "repo");
        var home = Path.Combine(_base, "ws", "home");
        var data = Path.Combine(_base, "store", "projects", "demo");

        Assert.Contains("contain the project folder", FolderKnowledge.Problem(Path.Combine(_base, "code"), repo, home));
        Assert.Contains("contain the workspace home folder", FolderKnowledge.Problem(Path.Combine(_base, "ws"), repo, home));
        Assert.Contains("contain Autopilot's data folder", FolderKnowledge.Problem(Path.Combine(_base, "store", "projects"), repo, home, data));
        var worktrees = GitClient.DefaultWorktreeRoot(repo);
        Assert.Contains("agents' worktrees", FolderKnowledge.Problem(worktrees, repo, home));
        Assert.Contains("agents' worktrees", FolderKnowledge.Problem(Path.GetDirectoryName(worktrees), repo, home));
        Assert.Contains("root of the file system", FolderKnowledge.Problem(Path.GetPathRoot(_base), repo, home));

        // Whole segments only.
        Assert.Null(FolderKnowledge.Problem(Path.Combine(_base, "cod"), repo, home, data));
        Assert.Null(FolderKnowledge.Problem(Path.Combine(_base, "w"), repo, home, data));
    }

    [Fact]
    public void The_containing_check_ignores_case_only_where_the_file_system_usually_does()
    {
        var problem = FolderKnowledge.Problem(Path.Combine(_base, "CODE"), Path.Combine(_base, "code", "repo"), Path.Combine(_base, "ws", "home"));

        Assert.Equal(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(), problem is not null);
    }

    [Fact]
    public void An_entry_path_resolves_only_inside_the_folder()
    {
        Assert.NotNull(FolderKnowledge.ResolveFile(_folder, "folder/rules/shared.md", out var bad));
        Assert.False(bad);
        Assert.Null(FolderKnowledge.ResolveFile(_folder, "folder/nope.md", out bad));
        Assert.False(bad);
        foreach (var path in new[] { "folder/../x.md", "folder//x.md", "folder/ignored.txt", "home/x.md", "/folder/x.md", "folder/C:/x.md" })
        {
            Assert.Null(FolderKnowledge.ResolveFile(_folder, path, out bad));
            Assert.True(bad, path);
        }
    }
}
