using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autopilot.Core.Config;

namespace Autopilot.Web.Tests;

/// <summary>The Decisions API: list, read, create, edit, supersede and delete ADR files; path safety; nothing is committed.</summary>
public sealed class DecisionsApiTests
{
    private const string Base = "/api/projects/demo/decisions";
    private const string Folder = "docs/adr";

    private static string Adr(string number, string title, string status = "accepted", string extra = "") =>
        $"# {number}. {title}\n\n## Status\n\n{status}\n\n## Date\n\n2026-11-29\n\n## Context\n\nWhy.\n\n## Decision\n\nWhat.\n{extra}\n## Consequences\n\nCost.\n";

    private static string Abs(UiFixture ui, string rel) => Path.Combine(ui.RepoFolder, rel);

    private static void Write(UiFixture ui, string rel, string text)
    {
        var path = Abs(ui, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static async Task<UiFixture> Start(params (string File, string Text)[] files)
    {
        var ui = new UiFixture();
        await ui.CreateProjectAsync();
        foreach (var (file, text) in files) Write(ui, $"{Folder}/{file}", text);
        return ui;
    }

    private static string[] Snapshot(UiFixture ui) =>
        [.. Directory.GetFiles(ui.RepoFolder, "*", SearchOption.AllDirectories).Where(f => !f.Contains(Path.DirectorySeparatorChar + ".git" + Path.DirectorySeparatorChar))
            .Order().Select(f => f + "|" + File.ReadAllText(f))];

    private static string VersionOf(JsonElement record) => record.GetProperty("version").GetString()!;

    [Fact]
    public async Task List_returns_numbered_records_with_title_status_and_date_and_skips_the_readme_and_template()
    {
        await using var ui = await Start(
            ("0001-first.md", Adr("0001", "First decision")),
            ("0002-second.md", Adr("0002", "Second one", "superseded by 0003")),
            ("0003-third.md", Adr("0003", "Third one", "proposed")),
            ("README.md", "# Index\n"), ("template.md", "# NNNN. Title\n"), ("notes.txt", "x"), ("12-bad.md", "# x\n"));

        var (status, body) = await ui.GetAsync(Base);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(Folder, body.GetProperty("path").GetString());
        Assert.True(body.GetProperty("hasTemplate").GetBoolean());
        var items = body.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["0001", "0002", "0003"], items.Select(i => i.GetProperty("number").GetString()));
        Assert.Equal("First decision", items[0].GetProperty("title").GetString());
        Assert.Equal("accepted", items[0].GetProperty("statusKind").GetString());
        Assert.Equal("2026-11-29", items[0].GetProperty("date").GetString());
        Assert.Equal("superseded", items[1].GetProperty("statusKind").GetString());
        Assert.Equal("0003", items[1].GetProperty("supersededBy").GetString());
        Assert.Equal("proposed", items[2].GetProperty("statusKind").GetString());
    }

    [Fact]
    public async Task List_of_a_project_without_the_folder_is_empty_and_creates_nothing()
    {
        await using var ui = await Start();

        var (status, body) = await ui.GetAsync(Base);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(body.GetProperty("exists").GetBoolean());
        Assert.Empty(body.GetProperty("items").EnumerateArray());
        Assert.False(Directory.Exists(Abs(ui, Folder)));
    }

    [Fact]
    public async Task The_adr_path_setting_moves_the_folder()
    {
        await using var ui = await Start();
        var file = Path.Combine(ui.Workspace.ProjectFolder("demo"), AutopilotConfig.FileName);
        var json = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        json["adr"] = new JsonObject { ["path"] = "docs/decisions" };
        File.WriteAllText(file, json.ToJsonString());
        Write(ui, "docs/decisions/0001-here.md", Adr("0001", "Here"));
        Write(ui, $"{Folder}/0001-there.md", Adr("0001", "There"));

        var (_, body) = await ui.GetAsync(Base);

        Assert.Equal("docs/decisions", body.GetProperty("path").GetString());
        Assert.Equal(["Here"], body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("title").GetString()));
    }

    [Fact]
    public async Task Read_returns_the_markdown_a_version_the_missing_headings_and_the_records_that_link_to_it()
    {
        await using var ui = await Start(
            ("0001-first.md", Adr("0001", "First")),
            ("0002-second.md", Adr("0002", "Second", extra: "\nSee [first](0001-first.md).\n")),
            ("0003-bare.md", "# 0003. Bare\n\n## Status\n\nproposed\n"));

        var (status, first) = await ui.GetAsync($"{Base}/record?file=0001-first.md");
        var (_, bare) = await ui.GetAsync($"{Base}/record?file=0003-bare.md");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("## Decision", first.GetProperty("markdown").GetString());
        Assert.False(string.IsNullOrEmpty(VersionOf(first)));
        Assert.Empty(first.GetProperty("missingHeadings").EnumerateArray());
        Assert.Equal(["0002-second.md"], first.GetProperty("linkedFrom").EnumerateArray().Select(l => l.GetProperty("file").GetString()));
        Assert.Equal(["Date", "Context", "Decision", "Consequences"], bare.GetProperty("missingHeadings").EnumerateArray().Select(h => h.GetString()));
    }

    [Theory]
    [InlineData("../etc/passwd")]
    [InlineData("..%5C..%5Cwin.ini")]
    [InlineData("docs/adr/0001-first.md")]
    [InlineData("0001-first.txt")]
    [InlineData("/0001-first.md")]
    [InlineData("README.md")]
    [InlineData("0001-First.md")]
    [InlineData("")]
    public async Task Read_rejects_a_name_that_is_not_a_decision_record_file(string file)
    {
        await using var ui = await Start(("0001-first.md", Adr("0001", "First")), ("README.md", "# Index\n"));

        var (status, _) = await ui.GetAsync($"{Base}/record?file={file}");

        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Fact]
    public async Task Read_of_a_missing_record_is_404()
    {
        await using var ui = await Start();

        var (status, _) = await ui.GetAsync($"{Base}/record?file=0009-nothing.md");

        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public async Task Create_takes_the_next_number_fills_the_template_and_leaves_the_status_proposed()
    {
        await using var ui = await Start(
            ("0001-first.md", Adr("0001", "First")), ("0007-seventh.md", Adr("0007", "Seventh")),
            ("template.md", "# NNNN. Title of the decision\n\n## Status\n\nproposed | accepted | superseded by NNNN\n\n## Date\n\nYYYY-MM-DD\n\n## Context\n\nTemplate context.\n"));

        var (status, body) = await ui.SendAsync(HttpMethod.Post, $"{Base}/record", new { title = "Use Postgres for tasks!" });

        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal("0008-use-postgres-for-tasks.md", body.GetProperty("file").GetString());
        Assert.Equal("Use Postgres for tasks!", body.GetProperty("title").GetString());
        Assert.Equal("proposed", body.GetProperty("statusKind").GetString());
        var text = File.ReadAllText(Abs(ui, $"{Folder}/0008-use-postgres-for-tasks.md"));
        Assert.StartsWith("# 0008. Use Postgres for tasks!\n", text);
        Assert.Contains("Template context.", text);
        Assert.DoesNotContain("YYYY-MM-DD", text);
    }

    [Fact]
    public async Task Create_starts_the_folder_and_numbering_when_the_project_has_no_records()
    {
        await using var ui = await Start();

        var (status, body) = await ui.SendAsync(HttpMethod.Post, $"{Base}/record", new { title = "First one" });

        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal("0001-first-one.md", body.GetProperty("file").GetString());
        Assert.True(File.Exists(Abs(ui, $"{Folder}/0001-first-one.md")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("two\nlines")]
    public async Task Create_rejects_a_bad_title_and_writes_nothing(string title)
    {
        await using var ui = await Start(("0001-first.md", Adr("0001", "First")));
        var before = Snapshot(ui);

        var (status, _) = await ui.SendAsync(HttpMethod.Post, $"{Base}/record", new { title });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(before, Snapshot(ui));
    }

    [Fact]
    public async Task Put_with_the_loaded_version_writes_the_text_and_a_stale_version_is_409()
    {
        await using var ui = await Start(("0001-first.md", Adr("0001", "First")));
        var (_, loaded) = await ui.GetAsync($"{Base}/record?file=0001-first.md");
        var version = VersionOf(loaded);

        var (status, saved) = await ui.SendAsync(HttpMethod.Put, $"{Base}/record", new { file = "0001-first.md", markdown = Adr("0001", "First, edited"), version });
        var (stale, _) = await ui.SendAsync(HttpMethod.Put, $"{Base}/record", new { file = "0001-first.md", markdown = Adr("0001", "Again"), version });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("First, edited", saved.GetProperty("title").GetString());
        Assert.NotEqual(version, VersionOf(saved));
        Assert.Equal(HttpStatusCode.Conflict, stale);
        Assert.Contains("First, edited", File.ReadAllText(Abs(ui, $"{Folder}/0001-first.md")));
    }

    [Theory]
    [InlineData("# 0002. Wrong number\n\n## Status\n\naccepted\n")]
    [InlineData("No heading line\n")]
    [InlineData("   \n")]
    public async Task Put_refuses_a_text_whose_first_line_does_not_carry_the_files_number(string text)
    {
        await using var ui = await Start(("0001-first.md", Adr("0001", "First")));
        var (_, loaded) = await ui.GetAsync($"{Base}/record?file=0001-first.md");
        var before = Snapshot(ui);

        var (status, _) = await ui.SendAsync(HttpMethod.Put, $"{Base}/record", new { file = "0001-first.md", markdown = text, version = VersionOf(loaded) });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(before, Snapshot(ui));
    }

    [Fact]
    public async Task Put_with_a_traversal_name_writes_nothing()
    {
        await using var ui = await Start(("0001-first.md", Adr("0001", "First")));
        var before = Snapshot(ui);

        var (status, _) = await ui.SendAsync(HttpMethod.Put, $"{Base}/record", new { file = "../outside.md", markdown = "# 0001. x\n", version = "x" });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(before, Snapshot(ui));
        Assert.False(File.Exists(Abs(ui, "docs/outside.md")));
    }

    [Fact]
    public async Task Supersede_sets_the_old_record_to_superseded_and_accepts_a_proposed_replacement()
    {
        await using var ui = await Start(("0001-old.md", Adr("0001", "Old")), ("0002-new.md", Adr("0002", "New", "proposed")));
        var (_, old) = await ui.GetAsync($"{Base}/record?file=0001-old.md");

        var (status, body) = await ui.SendAsync(HttpMethod.Post, $"{Base}/supersede", new { file = "0001-old.md", by = "0002", version = VersionOf(old) });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("superseded by 0002", body.GetProperty("superseded").GetProperty("status").GetString());
        Assert.Equal("accepted", body.GetProperty("by").GetProperty("status").GetString());
        var text = File.ReadAllText(Abs(ui, $"{Folder}/0001-old.md"));
        Assert.Contains("## Status\n\nsuperseded by 0002\n\n## Date", text);
        Assert.Contains("## Context\n\nWhy.", text);
    }

    [Fact]
    public async Task Supersede_keeps_the_line_endings_of_the_files()
    {
        await using var ui = await Start(("0001-old.md", Adr("0001", "Old").Replace("\n", "\r\n")), ("0002-new.md", Adr("0002", "New")));
        var (_, old) = await ui.GetAsync($"{Base}/record?file=0001-old.md");

        await ui.SendAsync(HttpMethod.Post, $"{Base}/supersede", new { file = "0001-old.md", by = "0002", version = VersionOf(old) });

        var bytes = File.ReadAllText(Abs(ui, $"{Folder}/0001-old.md"));
        Assert.Contains("superseded by 0002\r\n", bytes);
        Assert.DoesNotContain("\n", bytes.Replace("\r\n", ""));
    }

    [Fact]
    public async Task Supersede_refuses_itself_a_missing_replacement_and_an_already_superseded_record()
    {
        await using var ui = await Start(("0001-a.md", Adr("0001", "A", "superseded by 0002")), ("0002-b.md", Adr("0002", "B")), ("0003-c.md", Adr("0003", "C")));
        var (_, a) = await ui.GetAsync($"{Base}/record?file=0001-a.md");
        var (_, c) = await ui.GetAsync($"{Base}/record?file=0003-c.md");

        var (self, _) = await ui.SendAsync(HttpMethod.Post, $"{Base}/supersede", new { file = "0003-c.md", by = "0003", version = VersionOf(c) });
        var (missing, _) = await ui.SendAsync(HttpMethod.Post, $"{Base}/supersede", new { file = "0003-c.md", by = "0009", version = VersionOf(c) });
        var (again, _) = await ui.SendAsync(HttpMethod.Post, $"{Base}/supersede", new { file = "0001-a.md", by = "0003", version = VersionOf(a) });
        var (replacedByOld, _) = await ui.SendAsync(HttpMethod.Post, $"{Base}/supersede", new { file = "0003-c.md", by = "0001", version = VersionOf(c) });

        Assert.Equal(HttpStatusCode.BadRequest, self);
        Assert.Equal(HttpStatusCode.NotFound, missing);
        Assert.Equal(HttpStatusCode.Conflict, again);
        Assert.Equal(HttpStatusCode.Conflict, replacedByOld);
    }

    [Fact]
    public async Task Delete_removes_the_file_and_names_the_records_that_linked_to_it()
    {
        await using var ui = await Start(("0001-first.md", Adr("0001", "First")), ("0002-second.md", Adr("0002", "Second", extra: "\nSee 0001-first.md.\n")));
        var (_, loaded) = await ui.GetAsync($"{Base}/record?file=0001-first.md");
        Assert.Equal(["0002-second.md"], loaded.GetProperty("linkedFrom").EnumerateArray().Select(l => l.GetProperty("file").GetString()));

        var (status, body) = await ui.SendAsync(HttpMethod.Delete, $"{Base}/record?file=0001-first.md&version={VersionOf(loaded)}");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["0002-second.md"], body.GetProperty("linkedFrom").EnumerateArray().Select(l => l.GetString()));
        Assert.False(File.Exists(Abs(ui, $"{Folder}/0001-first.md")));
        Assert.True(File.Exists(Abs(ui, $"{Folder}/0002-second.md")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("deadbeef")]
    public async Task Delete_without_the_loaded_version_is_409_and_keeps_the_file(string version)
    {
        await using var ui = await Start(("0001-first.md", Adr("0001", "First")));

        var (status, _) = await ui.SendAsync(HttpMethod.Delete, $"{Base}/record?file=0001-first.md&version={version}");

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.True(File.Exists(Abs(ui, $"{Folder}/0001-first.md")));
    }

    [Theory]
    [InlineData("README.md")]
    [InlineData("template.md")]
    [InlineData("../../CLAUDE.md")]
    public async Task Delete_never_touches_a_file_that_is_not_a_numbered_record(string file)
    {
        await using var ui = await Start(("README.md", "# Index\n"), ("template.md", "# NNNN. T\n"));
        Write(ui, "CLAUDE.md", "keep");
        var before = Snapshot(ui);

        var (status, _) = await ui.SendAsync(HttpMethod.Delete, $"{Base}/record?file={Uri.EscapeDataString(file)}&version=x");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(before, Snapshot(ui));
    }

    [Fact]
    public async Task A_record_that_is_a_symbolic_link_is_not_listed_read_or_written()
    {
        await using var ui = await Start(("0001-first.md", Adr("0001", "First")));
        Write(ui, "outside/secret.md", "# 0002. Secret\n");
        try { File.CreateSymbolicLink(Abs(ui, $"{Folder}/0002-link.md"), Abs(ui, "outside/secret.md")); }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { return; } // this machine may not create links

        var (_, list) = await ui.GetAsync(Base);
        var (read, _) = await ui.GetAsync($"{Base}/record?file=0002-link.md");
        var (write, _) = await ui.SendAsync(HttpMethod.Put, $"{Base}/record", new { file = "0002-link.md", markdown = "# 0002. Changed\n", version = "x" });

        Assert.Equal(["0001"], list.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("number").GetString()));
        Assert.Equal(HttpStatusCode.NotFound, read);
        Assert.NotEqual(HttpStatusCode.OK, write);
        Assert.Equal("# 0002. Secret\n", File.ReadAllText(Abs(ui, "outside/secret.md")));
    }

    [Fact]
    public async Task A_folder_that_is_a_symbolic_link_is_refused()
    {
        await using var ui = await Start();
        Write(ui, "elsewhere/0001-x.md", Adr("0001", "X"));
        Directory.CreateDirectory(Abs(ui, "docs"));
        try { Directory.CreateSymbolicLink(Abs(ui, Folder), Abs(ui, "elsewhere")); }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { return; }

        var (list, _) = await ui.GetAsync(Base);
        var (create, _) = await ui.SendAsync(HttpMethod.Post, $"{Base}/record", new { title = "Nope" });

        Assert.Equal(HttpStatusCode.BadRequest, list);
        Assert.Equal(HttpStatusCode.BadRequest, create);
        Assert.Equal(["0001-x.md"], Directory.GetFiles(Abs(ui, "elsewhere")).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("/abs")]
    [InlineData("C:/x")]
    [InlineData("")]
    public void The_config_check_refuses_an_adr_path_outside_the_project(string path)
    {
        var problems = ConfigLoader.Validate(new AutopilotConfig { Adr = new AdrConfig { Path = path }, Commands = new CommandsConfig { Build = "b", Test = "t" } });

        Assert.Contains(problems, p => p.StartsWith("adr.path"));
    }

    [Fact]
    public void The_adr_path_defaults_to_docs_adr_and_a_normal_path_passes()
    {
        Assert.Equal("docs/adr", new AutopilotConfig().Adr.Path);
        var problems = ConfigLoader.Validate(new AutopilotConfig { Adr = new AdrConfig { Path = "docs/decisions" }, Commands = new CommandsConfig { Build = "b", Test = "t" } });
        Assert.DoesNotContain(problems, p => p.StartsWith("adr.path"));
    }

    [Fact]
    public void Git_status_output_becomes_one_state_and_path_per_file_and_a_rename_counts_once()
    {
        var files = DecisionRecords.ParseStatus(" M docs/adr/0001-a.md\0?? docs/adr/0009-new.md\0R  docs/adr/0003-new.md\0docs/adr/0003-old.md\0 D docs/adr/0004-gone.md\0");

        Assert.Equal(
            ["modified docs/adr/0001-a.md", "new docs/adr/0009-new.md", "renamed docs/adr/0003-new.md", "deleted docs/adr/0004-gone.md"],
            files.Select(f => JsonSerializer.SerializeToElement(f)).Select(e => e.GetProperty("state").GetString() + " " + e.GetProperty("path").GetString()));
    }

    [Fact]
    public async Task List_shows_the_changed_files_of_the_folder_from_a_read_only_git_status()
    {
        await using var ui = await Start(("0001-first.md", Adr("0001", "First")));
        Directory.Delete(Path.Combine(ui.RepoFolder, ".git"), true);
        try { await ChangedFilesAsync(ui); }
        finally { UnlockGitObjects(ui.RepoFolder); } // git writes read-only object files; the fixture deletes the folder afterwards
    }

    private static void UnlockGitObjects(string repo)
    {
        var git = Path.Combine(repo, ".git");
        if (!Directory.Exists(git)) return;
        foreach (var f in Directory.GetFiles(git, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
    }

    private static async Task ChangedFilesAsync(UiFixture ui)
    {
        if (!Git(ui.RepoFolder, "init", "-q") || !Git(ui.RepoFolder, "add", ".") ||
            !Git(ui.RepoFolder, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "init", "--no-gpg-sign")) return; // no usable git here
        var (_, clean) = await ui.GetAsync(Base);
        Write(ui, $"{Folder}/0001-first.md", Adr("0001", "First, changed"));
        Write(ui, $"{Folder}/0002-second.md", Adr("0002", "Second"));

        var (_, dirty) = await ui.GetAsync(Base);

        Assert.Empty(clean.GetProperty("changed").EnumerateArray());
        Assert.Equal(
            ["modified docs/adr/0001-first.md", "new docs/adr/0002-second.md"],
            dirty.GetProperty("changed").EnumerateArray().Select(c => c.GetProperty("state").GetString() + " " + c.GetProperty("path").GetString()));
    }

    private static bool Git(string folder, params string[] args)
    {
        try
        {
            var info = new ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) info.ArgumentList.Add(a);
            using var p = Autopilot.Core.Process.GitExecutable.Start(info)!;
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }
}
