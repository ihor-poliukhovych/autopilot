using System.Net;
using System.Text.Json;
using Autopilot.Core.Config;

namespace Autopilot.Web.Tests;

/// <summary>Task 923: the Workspace group of the Knowledge page (the home folder of ADR 0129) and its place in "What the agents get".</summary>
public sealed class KnowledgeHomeApiTests
{
    private const string Base = "/api/projects/demo/kb";

    private static string HomeFolder(UiFixture ui) => Path.Combine(ui.Workspace.Root, "home");

    private static void WriteHome(UiFixture ui, string relative, string text)
    {
        var file = Path.Combine(HomeFolder(ui), relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    private static async Task<UiFixture> WithHomeAsync()
    {
        var ui = new UiFixture();
        await ui.CreateProjectAsync();
        WriteHome(ui, "AGENTS.md", "---\ntitle: My style\nkind: context\n---\nAlways write short sentences.\n");
        WriteHome(ui, "knowledge/rules/naming.md", "---\ntitle: Naming\nkind: rule\nalways: true\n---\nName things after what they do.\n");
        return ui;
    }

    private static async Task<string> AgentContextAsync(UiFixture ui)
    {
        var (status, body) = await ui.GetAsync($"{Base}/entry?path=system/agent-context");
        Assert.Equal(HttpStatusCode.OK, status);
        return body.GetProperty("markdown").GetString()!;
    }

    [Fact]
    public async Task The_tree_has_a_workspace_group_with_the_folder_the_hash_and_the_home_entries()
    {
        await using var ui = await WithHomeAsync();

        var (status, body) = await ui.GetAsync($"{Base}/tree");

        Assert.Equal(HttpStatusCode.OK, status);
        var group = body.GetProperty("workspace");
        Assert.Equal(HomeFolder(ui), group.GetProperty("folder").GetString());
        Assert.Matches("^[0-9a-f]{12}$", group.GetProperty("hash").GetString()!);
        Assert.Equal(JsonValueKind.Null, group.GetProperty("warning").ValueKind);
        Assert.Equal(["home/AGENTS.md", "home/rules/naming.md"], group.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("path").GetString()));
    }

    [Fact]
    public async Task Without_a_home_folder_the_group_is_empty_and_nothing_is_created()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (_, body) = await ui.GetAsync($"{Base}/tree");

        var group = body.GetProperty("workspace");
        Assert.False(group.GetProperty("exists").GetBoolean());
        Assert.Empty(group.GetProperty("entries").EnumerateArray());
        Assert.False(Directory.Exists(HomeFolder(ui)));
    }

    [Fact]
    public async Task A_home_entry_opens_with_its_folder_and_is_edited_in_its_file_without_a_pull_request()
    {
        await using var ui = await WithHomeAsync();
        var (status, loaded) = await ui.GetAsync($"{Base}/entry?path=home/rules/naming.md");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Naming", loaded.GetProperty("title").GetString());
        Assert.Equal(Path.Combine(HomeFolder(ui), "knowledge", "rules", "naming.md"), loaded.GetProperty("home").GetProperty("file").GetString());

        var (put, saved) = await ui.SendAsync(HttpMethod.Put, $"{Base}/entry", new
        {
            path = "home/rules/naming.md", title = "Naming", kind = "rule", always = true, markdown = "Use plain words.\n",
            version = loaded.GetProperty("version").GetString(),
        });

        Assert.Equal(HttpStatusCode.OK, put);
        Assert.Contains("Use plain words.", File.ReadAllText(Path.Combine(HomeFolder(ui), "knowledge", "rules", "naming.md")));
        Assert.NotEqual(loaded.GetProperty("version").GetString(), saved.GetProperty("version").GetString());
        Assert.False(saved.TryGetProperty("update", out _));
    }

    [Fact]
    public async Task A_stale_version_and_a_path_outside_the_home_folder_are_refused()
    {
        await using var ui = await WithHomeAsync();

        var (stale, _) = await ui.SendAsync(HttpMethod.Put, $"{Base}/entry", new { path = "home/AGENTS.md", title = "X", kind = "context", markdown = "x", version = "deadbeef" });
        var (outside, _) = await ui.SendAsync(HttpMethod.Post, $"{Base}/entry", new { path = "home/../escape.md", title = "X", kind = "note", markdown = "x" });
        var (index, _) = await ui.SendAsync(HttpMethod.Post, $"{Base}/entry", new { path = "home/CLAUDE.md", title = "X", kind = "note", markdown = "x" });

        Assert.Equal(HttpStatusCode.Conflict, stale);
        Assert.Equal(HttpStatusCode.BadRequest, outside);
        Assert.Equal(HttpStatusCode.BadRequest, index);
        Assert.False(File.Exists(Path.Combine(ui.Workspace.Root, "escape.md")));
    }

    [Fact]
    public async Task What_the_agents_get_lists_the_home_entries_with_their_source_and_the_hash()
    {
        await using var ui = await WithHomeAsync();

        var text = await AgentContextAsync(ui);

        Assert.Contains("| Naming (`home/rules/naming.md`) - workspace home folder |", text);
        Assert.Contains(HomeFolder(ui), text);
        Assert.Matches("content hash `[0-9a-f]{12}`", text);
    }

    private static string SetFolder(UiFixture ui, string name = "notes")
    {
        var folder = Path.Combine(Path.GetDirectoryName(ui.RepoFolder)!, name);
        Directory.CreateDirectory(folder);
        var data = ui.Workspace.ProjectFolder("demo");
        ConfigLoader.Save(ConfigLoader.Load(ui.RepoFolder, data) with { Kb = new KbConfig { Folder = folder } }, ui.RepoFolder, data);
        return folder;
    }

    [Fact]
    public async Task Without_kb_folder_the_tree_has_no_folder_key_and_a_folder_entry_is_not_found()
    {
        await using var ui = await WithHomeAsync();

        var (_, tree) = await ui.GetAsync($"{Base}/tree");
        var (status, _) = await ui.GetAsync($"{Base}/entry?path=folder/a.md");

        Assert.False(tree.TryGetProperty("folder", out _));
        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public async Task A_file_added_on_disk_shows_on_the_next_tree_request_with_empty_marks_and_a_read_only_entry()
    {
        await using var ui = await WithHomeAsync();
        var folder = SetFolder(ui);
        File.WriteAllText(Path.Combine(folder, "empty.md"), string.Empty);
        Directory.CreateDirectory(Path.Combine(folder, "later"));

        var (_, first) = await ui.GetAsync($"{Base}/tree");
        var group = first.GetProperty("folder");
        Assert.Equal(folder, group.GetProperty("path").GetString());
        Assert.True(group.GetProperty("exists").GetBoolean());
        Assert.Equal(JsonValueKind.Null, group.GetProperty("hash").ValueKind);
        Assert.Equal(JsonValueKind.Null, group.GetProperty("warning").ValueKind);
        var nodes = group.GetProperty("nodes").EnumerateArray().ToList();
        Assert.Equal(["folder/empty.md", "folder/later"], nodes.Select(n => n.GetProperty("path").GetString()).Order());
        Assert.All(nodes, n => Assert.True(n.GetProperty("empty").GetBoolean()));

        File.WriteAllText(Path.Combine(folder, "new.md"), "---\ntitle: New\nkind: rule\n---\nBody.\n");
        var (_, second) = await ui.GetAsync($"{Base}/tree");
        var added = second.GetProperty("folder").GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("path").GetString() == "folder/new.md");
        Assert.Equal("New", added.GetProperty("title").GetString());
        Assert.False(added.GetProperty("empty").GetBoolean());
        Assert.Matches("^[0-9a-f]{12}$", second.GetProperty("folder").GetProperty("hash").GetString()!);

        var (ok, entry) = await ui.GetAsync($"{Base}/entry?path=folder/new.md");
        Assert.Equal(HttpStatusCode.OK, ok);
        Assert.Equal(Path.Combine(folder, "new.md"), entry.GetProperty("folder").GetProperty("file").GetString());
        var (_, emptyEntry) = await ui.GetAsync($"{Base}/entry?path=folder/empty.md");
        Assert.True(emptyEntry.GetProperty("empty").GetBoolean());
        Assert.Equal(string.Empty, emptyEntry.GetProperty("markdown").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await ui.GetAsync($"{Base}/entry?path=folder/none.md")).Item1);
        Assert.Equal(HttpStatusCode.BadRequest, (await ui.GetAsync($"{Base}/entry?path=folder/../x.md")).Item1);
    }

    [Fact]
    public async Task The_page_cannot_write_to_the_knowledge_folder_and_a_missing_folder_gives_a_warning()
    {
        await using var ui = await WithHomeAsync();
        var folder = SetFolder(ui);
        var body = new { path = "folder/x.md", title = "X", kind = "note", markdown = "x", version = "v" };

        var (post, _) = await ui.SendAsync(HttpMethod.Post, $"{Base}/entry", body);
        var (put, _) = await ui.SendAsync(HttpMethod.Put, $"{Base}/entry", body);
        var (del, _) = await ui.SendAsync(HttpMethod.Delete, $"{Base}/entry?path=folder/x.md&version=v");

        Assert.Equal([HttpStatusCode.BadRequest, HttpStatusCode.BadRequest, HttpStatusCode.BadRequest], [post, put, del]);
        Assert.False(File.Exists(Path.Combine(folder, "x.md")));

        Directory.Delete(folder);
        var (_, tree) = await ui.GetAsync($"{Base}/tree");
        var group = tree.GetProperty("folder");
        Assert.False(group.GetProperty("exists").GetBoolean());
        Assert.Contains("was not found", group.GetProperty("warning").GetString());
        Assert.Empty(group.GetProperty("nodes").EnumerateArray());
    }

    [Fact]
    public async Task The_folder_check_counts_files_and_refuses_a_relative_path()
    {
        await using var ui = await WithHomeAsync();
        var folder = SetFolder(ui, "checked");
        Directory.CreateDirectory(Path.Combine(folder, "sub"));
        File.WriteAllText(Path.Combine(folder, "a.md"), string.Empty);
        File.WriteAllText(Path.Combine(folder, "sub", "b.md"), "text");

        var (_, found) = await ui.PostAsync($"{Base}/folder-check", new { path = folder });
        var (_, relative) = await ui.PostAsync($"{Base}/folder-check", new { path = "notes" });

        Assert.True(found.GetProperty("ok").GetBoolean());
        Assert.Equal([2, 1, 1], [found.GetProperty("files").GetInt32(), found.GetProperty("folders").GetInt32(), found.GetProperty("empty").GetInt32()]);
        Assert.False(relative.GetProperty("ok").GetBoolean());
        Assert.NotNull(relative.GetProperty("problem").GetString());
    }

    [Fact]
    public async Task The_folder_check_is_refused_without_the_page_header_or_from_another_origin_and_is_not_a_get()
    {
        await using var ui = await WithHomeAsync();
        var body = new { path = SetFolder(ui, "guarded") };

        using var noHeader = ui.Request(HttpMethod.Post, $"{Base}/folder-check", body);
        noHeader.Headers.Remove(SessionGuard.RequestHeader);
        using var foreign = ui.Request(HttpMethod.Post, $"{Base}/folder-check", body);
        foreign.Headers.Remove("Origin");
        foreign.Headers.Add("Origin", "http://example.com");

        using var refusedHeader = await ui.Client.SendAsync(noHeader);
        using var refusedOrigin = await ui.Client.SendAsync(foreign);
        using var get = await ui.Client.SendAsync(ui.Request(HttpMethod.Get, $"{Base}/folder-check?path={Uri.EscapeDataString(body.path)}"));

        Assert.Equal(HttpStatusCode.Forbidden, refusedHeader.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, refusedOrigin.StatusCode);
        Assert.False(get.Content.Headers.ContentType?.MediaType == "application/json" && get.IsSuccessStatusCode);
    }

    [Fact]
    public async Task The_folder_check_refuses_a_device_path_to_a_folder_that_exists_and_counts_nothing()
    {
        await using var ui = await WithHomeAsync();
        var folder = SetFolder(ui, "device");
        File.WriteAllText(Path.Combine(folder, "a.md"), "text");

        foreach (var path in new[] { @"\\?\" + folder, @"\\server\share", "//server/share" })
        {
            var (_, result) = await ui.PostAsync($"{Base}/folder-check", new { path });

            Assert.False(result.GetProperty("ok").GetBoolean(), path);
            Assert.Contains("network path", result.GetProperty("problem").GetString());
            Assert.Equal(0, result.GetProperty("files").GetInt32());
        }
    }

    [Fact]
    public async Task The_folder_check_stops_after_a_number_of_entries_of_any_kind()
    {
        await using var ui = await WithHomeAsync();
        var folder = SetFolder(ui, "big");
        for (var i = 0; i < 5; i++)
        {
            File.WriteAllText(Path.Combine(folder, $"{i}.txt"), "not markdown");
            Directory.CreateDirectory(Path.Combine(folder, $"d{i}"));
            File.WriteAllText(Path.Combine(folder, $"d{i}", "x.md"), "text");
        }

        var (files, folders, _) = KnowledgeFolderPages.Count(folder, maxEntries: 3);
        var all = KnowledgeFolderPages.Count(folder);

        Assert.True(files + folders <= 3);
        Assert.Equal((5, 5, 0), all);
    }

    [Fact]
    public async Task A_project_with_home_false_gets_no_home_entries()
    {
        await using var ui = await WithHomeAsync();
        var data = ui.Workspace.ProjectFolder("demo");
        ConfigLoader.Save(ConfigLoader.Load(ui.RepoFolder, data) with { Home = false }, ui.RepoFolder, data);

        var text = await AgentContextAsync(ui);

        Assert.DoesNotContain("home/rules/naming.md", text);
        Assert.Contains("\"home\": false", text);
        // The folder is still Autopilot's own and stays listed and editable on the page.
        var (_, tree) = await ui.GetAsync($"{Base}/tree");
        Assert.Equal(2, tree.GetProperty("workspace").GetProperty("entries").GetArrayLength());
    }
}
