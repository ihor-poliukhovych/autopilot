using System.Net;

namespace Autopilot.Web.Tests;

/// <summary>Write endpoints of the knowledge base: create, update, delete, conflicts, validation, path rejection.</summary>
public sealed class KnowledgeWriteApiTests
{
    private const string Base = "/api/projects/demo/kb/entry";
    private const string Path1 = "docs/knowledge/a.md";

    private static string Abs(UiFixture ui, string rel) => System.IO.Path.Combine(ui.RepoFolder, rel);

    private static void Write(UiFixture ui, string rel, string text)
    {
        var path = Abs(ui, rel);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static object NewBody(string path = Path1, string title = "Alpha", string kind = "rule", string? version = null, string markdown = "Body A\n") =>
        new { path, title, kind, tags = new[] { "x", "y" }, markdown, version };

    private static string[] Snapshot(UiFixture ui) =>
        [.. Directory.GetFiles(ui.RepoFolder, "*", SearchOption.AllDirectories).Where(f => !f.Contains(System.IO.Path.DirectorySeparatorChar + ".git" + System.IO.Path.DirectorySeparatorChar))
            .Order().Select(f => f + "|" + File.ReadAllText(f))];

    [Fact]
    public async Task Post_creates_the_file_with_front_matter_and_returns_the_entry_with_version()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, body) = await ui.SendAsync(HttpMethod.Post, Base, NewBody());

        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal("Alpha", body.GetProperty("title").GetString());
        Assert.Equal("rule", body.GetProperty("kind").GetString());
        Assert.False(string.IsNullOrEmpty(body.GetProperty("version").GetString()));
        var text = File.ReadAllText(Abs(ui, Path1));
        Assert.StartsWith("---\ntitle: Alpha\nkind: rule\ntags: [x, y]\n---\n", text);
        Assert.Contains("Body A", text);
        var (_, got) = await ui.GetAsync($"{Base}?path={Path1}");
        Assert.Equal(body.GetProperty("version").GetString(), got.GetProperty("version").GetString());
    }

    [Fact]
    public async Task Post_to_an_existing_path_is_409_and_keeps_the_file()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        Write(ui, Path1, "---\ntitle: Old\nkind: note\n---\nOld body\n");
        var before = Snapshot(ui);

        var (status, _) = await ui.SendAsync(HttpMethod.Post, Base, NewBody());

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal(before, Snapshot(ui));
    }

    [Fact]
    public async Task Put_with_the_loaded_version_updates_the_file_and_returns_a_new_version()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        Write(ui, Path1, "---\ntitle: Old\nkind: note\n---\nOld body\n");
        var (_, loaded) = await ui.GetAsync($"{Base}?path={Path1}");
        var version = loaded.GetProperty("version").GetString();

        var (status, body) = await ui.SendAsync(HttpMethod.Put, Base, NewBody(version: version, markdown: "New body\n"));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Alpha", body.GetProperty("title").GetString());
        Assert.NotEqual(version, body.GetProperty("version").GetString());
        Assert.Contains("New body", File.ReadAllText(Abs(ui, Path1)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("deadbeef")]
    public async Task Put_with_a_missing_or_stale_version_is_409_and_keeps_the_file(string? version)
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        Write(ui, Path1, "---\ntitle: Old\nkind: note\n---\nOld body\n");
        var before = Snapshot(ui);

        var (status, _) = await ui.SendAsync(HttpMethod.Put, Base, NewBody(version: version));

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal(before, Snapshot(ui));
    }

    [Fact]
    public async Task Put_after_the_file_changed_elsewhere_is_409()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        Write(ui, Path1, "---\ntitle: Old\nkind: note\n---\nOld body\n");
        var (_, loaded) = await ui.GetAsync($"{Base}?path={Path1}");
        Write(ui, Path1, "---\ntitle: Edited\nkind: note\n---\nSomeone else\n");

        var (status, _) = await ui.SendAsync(HttpMethod.Put, Base, NewBody(version: loaded.GetProperty("version").GetString()));

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("Someone else", File.ReadAllText(Abs(ui, Path1)));
    }

    [Fact]
    public async Task Put_and_delete_of_a_missing_entry_are_404()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (put, _) = await ui.SendAsync(HttpMethod.Put, Base, NewBody(version: "abc"));
        var (del, _) = await ui.SendAsync(HttpMethod.Delete, $"{Base}?path={Path1}&version=abc");

        Assert.Equal(HttpStatusCode.NotFound, put);
        Assert.Equal(HttpStatusCode.NotFound, del);
        Assert.False(File.Exists(Abs(ui, Path1)));
    }

    [Fact]
    public async Task Delete_with_the_current_version_removes_the_file()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        Write(ui, Path1, "---\ntitle: Old\nkind: note\n---\nOld body\n");
        var (_, loaded) = await ui.GetAsync($"{Base}?path={Path1}");

        var (status, _) = await ui.SendAsync(HttpMethod.Delete, $"{Base}?path={Path1}&version={loaded.GetProperty("version").GetString()}");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(File.Exists(Abs(ui, Path1)));
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("")]
    public async Task Delete_with_a_stale_or_missing_version_is_409_and_keeps_the_file(string version)
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        Write(ui, Path1, "---\ntitle: Old\nkind: note\n---\nOld body\n");

        var (status, _) = await ui.SendAsync(HttpMethod.Delete, $"{Base}?path={Path1}&version={version}");

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.True(File.Exists(Abs(ui, Path1)));
    }

    [Theory]
    [InlineData("rule", "")]
    [InlineData("rule", "   ")]
    [InlineData("bogus", "Alpha")]
    [InlineData("rule", "Line\nbreak")]
    public async Task Invalid_front_matter_is_400_and_writes_nothing(string kind, string title)
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var before = Snapshot(ui);

        var (status, _) = await ui.SendAsync(HttpMethod.Post, Base, NewBody(title: title, kind: kind));

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(before, Snapshot(ui));
    }

    [Theory]
    [InlineData("updated", "not-a-date")]
    [InlineData("tags", "a,b")]
    public async Task Malformed_fields_are_400_and_write_nothing(string field, string value)
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var before = Snapshot(ui);
        object body = field == "updated"
            ? new { path = Path1, title = "T", kind = "note", updated = value }
            : new { path = Path1, title = "T", kind = "note", tags = new[] { value } };

        var (status, _) = await ui.SendAsync(HttpMethod.Post, Base, body);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(before, Snapshot(ui));
    }

    [Theory]
    [InlineData("docs/knowledge/../../evil.md")]
    [InlineData("../evil.md")]
    [InlineData("/etc/evil.md")]
    [InlineData("C:/evil.md")]
    [InlineData("docs/knowledge/a.txt")]
    [InlineData("docs/knowledge/a")]
    [InlineData("docs/other/a.md")]
    [InlineData("evil.md")]
    [InlineData("docs/knowledgeX/a.md")]
    [InlineData("")]
    public async Task Bad_paths_are_rejected_on_every_write_and_nothing_is_written(string path)
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var before = Snapshot(ui);

        var (post, _) = await ui.SendAsync(HttpMethod.Post, Base, NewBody(path: path));
        var (put, _) = await ui.SendAsync(HttpMethod.Put, Base, NewBody(path: path, version: "x"));
        var (del, _) = await ui.SendAsync(HttpMethod.Delete, $"{Base}?path={Uri.EscapeDataString(path)}&version=x");

        Assert.Equal(HttpStatusCode.BadRequest, post);
        Assert.Equal(HttpStatusCode.BadRequest, put);
        Assert.Equal(HttpStatusCode.BadRequest, del);
        Assert.Equal(before, Snapshot(ui));
        Assert.False(File.Exists(System.IO.Path.Combine(ui.RepoFolder, "..", "evil.md")));
    }
}
