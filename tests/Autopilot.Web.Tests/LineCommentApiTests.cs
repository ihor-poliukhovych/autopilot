using System.Net;
using Autopilot.Core;
using Autopilot.Core.Diff;
using Autopilot.Core.Gate;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;

namespace Autopilot.Web.Tests;

/// <summary>Task 213, slice 1: the diff lines of a run and the line comments stored with it.</summary>
public sealed class LineCommentApiTests
{
    private const string Sample = """
        diff --git a/src/A.cs b/src/A.cs
        index 111..222 100644
        --- a/src/A.cs
        +++ b/src/A.cs
        @@ -1,3 +1,3 @@
         one
        -two
        +TWO
         three
        @@ -10,2 +10,3 @@ class X
         ten
        +eleven
         twelve
        diff --git a/old/B.cs b/new/B.cs
        similarity index 90%
        rename from old/B.cs
        rename to new/B.cs
        --- a/old/B.cs
        +++ b/new/B.cs
        @@ -1 +1 @@
        -x
        +y
        """;

    private static async Task<(UiFixture Ui, long RunId)> WithRunAsync()
    {
        var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var run = new RunStore(ui.Workspace, "demo").Record(
            new ImplementResult("5", ImplementOutcome.Rejected, "no", "autopilot/5", null, new GateDecision(GateOutcome.Rejected, [])), DateTimeOffset.UtcNow);
        return (ui, run.Id);
    }

    [Fact]
    public void The_parser_reads_added_removed_and_context_lines_in_several_hunks_and_a_rename()
    {
        var files = UnifiedDiffParser.Parse(Sample.ReplaceLineEndings("\n"));

        Assert.Equal(2, files.Count);
        var a = files[0];
        Assert.Equal("src/A.cs", a.Path);
        Assert.Equal((2, 1), (a.Added, a.Removed));
        Assert.Equal(2, a.Hunks.Count);
        Assert.Equal(["ctx", "del", "add", "ctx"], a.Hunks[0].Lines.Select(l => l.Kind));
        Assert.Equal(new DiffLineView("del", 2, null, "two"), a.Hunks[0].Lines[1]);
        Assert.Equal(new DiffLineView("add", null, 2, "TWO"), a.Hunks[0].Lines[2]);
        Assert.Equal(new DiffLineView("add", null, 11, "eleven"), a.Hunks[1].Lines[1]);
        Assert.Equal(new DiffLineView("ctx", 11, 12, "twelve"), a.Hunks[1].Lines[2]);
        Assert.Equal(("old/B.cs", "new/B.cs"), (files[1].OldPath, files[1].Path));
    }

    [Fact]
    public void The_parser_reads_a_file_name_that_looks_like_the_middle_of_the_header()
    {
        var file = Assert.Single(UnifiedDiffParser.Parse("diff --git a/x b/y.cs b/x b/y.cs\n--- a/x b/y.cs\n+++ b/x b/y.cs\n@@ -1 +1 @@\n-1\n+2\n"));

        Assert.Equal(("x b/y.cs", "x b/y.cs"), (file.OldPath, file.Path));
    }

    [Fact]
    public async Task A_comment_is_saved_with_the_run_and_listed_and_survives_a_new_store()
    {
        var (ui, runId) = await WithRunAsync();
        await using var owned = ui;

        var (status, saved) = await ui.PostAsync($"/api/projects/demo/runs/{runId}/line-comments",
            new { file = "src/A.cs", side = "new", line = 2, text = "  Use a constant here.  " });

        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal("Use a constant here.", saved.GetProperty("text").GetString());
        Assert.Equal(runId, saved.GetProperty("runId").GetInt64());
        Assert.Equal("5", saved.GetProperty("taskId").GetString());

        var (listStatus, list) = await ui.GetAsync("/api/projects/demo/tasks/5/line-comments");
        Assert.Equal(HttpStatusCode.OK, listStatus);
        var only = Assert.Single(list.EnumerateArray());
        Assert.Equal("src/A.cs", only.GetProperty("file").GetString());
        Assert.Equal(2, only.GetProperty("line").GetInt32());
        Assert.Equal("new", only.GetProperty("side").GetString());

        // The file lives in the project's data folder, so a new store (a restart) reads it back.
        Assert.Single(new LineCommentStore(ui.Workspace.ProjectFolder("demo")).ForTask("5"));
        var (_, other) = await ui.GetAsync("/api/projects/demo/tasks/6/line-comments");
        Assert.Empty(other.EnumerateArray());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n ")]
    public async Task An_empty_or_blank_comment_is_refused_and_not_stored(string text)
    {
        var (ui, runId) = await WithRunAsync();
        await using var owned = ui;

        var (status, _) = await ui.PostAsync($"/api/projects/demo/runs/{runId}/line-comments", new { file = "src/A.cs", side = "new", line = 2, text });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        var (_, list) = await ui.GetAsync("/api/projects/demo/tasks/5/line-comments");
        Assert.Empty(list.EnumerateArray());
    }

    [Fact]
    public async Task An_unknown_run_is_404_for_the_diff_lines_and_for_a_comment()
    {
        var (ui, _) = await WithRunAsync();
        await using var owned = ui;

        Assert.Equal(HttpStatusCode.NotFound, (await ui.GetAsync("/api/projects/demo/runs/999/diff-lines")).Status);
        Assert.Equal(HttpStatusCode.NotFound,
            (await ui.PostAsync("/api/projects/demo/runs/999/line-comments", new { file = "a", side = "new", line = 1, text = "x" })).Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("--output=x")]
    [InlineData("0123456789012345678901234567890123456789")]
    [InlineData("integration")]
    public async Task The_changed_lines_compare_with_the_base_commit_of_the_run_or_else_with_the_base_branch(string? baseFile)
    {
        var (ui, runId) = await WithRunAsync();
        await using var owned = ui;
        try
        {
            await GitAsync(ui.RepoFolder, "init", "-q", "-b", "main");
            await CommitAsync(ui.RepoFolder, "root.txt");
            await GitAsync(ui.RepoFolder, "checkout", "-q", "-b", "integration");
            var integration = await CommitAsync(ui.RepoFolder, "other-task.txt");
            await GitAsync(ui.RepoFolder, "checkout", "-q", "-b", "autopilot/5");
            await CommitAsync(ui.RepoFolder, "own.txt");

            var folder = Autopilot.Core.Local.ProjectPaths.RunFolder(ui.RepoFolder, "5", ui.Workspace.ProjectFolder("demo"));
            Directory.CreateDirectory(folder);
            if (baseFile is not null)
            {
                var text = baseFile == "integration" ? $"{baseFile} {integration}" : baseFile;
                File.WriteAllText(Path.Combine(folder, AutopilotPipeline.BaseFileName), text);
            }

            var (status, body) = await ui.GetAsync($"/api/projects/demo/runs/{runId}/diff-lines");

            Assert.Equal(HttpStatusCode.OK, status);
            var paths = body.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("path").GetString()).Order().ToArray();
            Assert.Equal(baseFile == "integration" ? ["own.txt"] : ["other-task.txt", "own.txt"], paths);

            // The read by scope has no such fallback: it says no, and the System diff tab then uses the read above.
            var (scopedStatus, scoped) = await ui.GetAsync($"/api/projects/demo/runs/{runId}/diff");
            Assert.Equal(baseFile == "integration", scopedStatus == HttpStatusCode.OK);
            Assert.Equal(baseFile == "integration", scoped.TryGetProperty("omittedFiles", out _));
        }
        finally
        {
            foreach (var f in Directory.GetFiles(Path.Combine(ui.RepoFolder, ".git"), "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(f, FileAttributes.Normal);
            }
        }
    }

    [Fact]
    public async Task A_very_big_change_lists_its_files_only_and_loads_one_file_and_unchanged_lines_on_request()
    {
        var (ui, runId) = await WithRunAsync();
        await using var owned = ui;
        try
        {
            await GitAsync(ui.RepoFolder, "init", "-q", "-b", "main");
            File.WriteAllText(Path.Combine(ui.RepoFolder, "outside.txt"), "not in the change");
            File.WriteAllLines(Path.Combine(ui.RepoFolder, "long.txt"), Enumerable.Range(1, 1200).Select(n => $"line {n}"));
            await GitAsync(ui.RepoFolder, "add", ".");
            await GitAsync(ui.RepoFolder, "-c", "user.name=t", "-c", "user.email=t@t", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "base");
            var baseCommit = (await Autopilot.Core.Process.ProcessRunner.RunAsync("git", ["rev-parse", "HEAD"], ui.RepoFolder)).StandardOutput.Trim();
            await GitAsync(ui.RepoFolder, "checkout", "-q", "-b", "autopilot/5");
            File.WriteAllLines(Path.Combine(ui.RepoFolder, "long.txt"), Enumerable.Range(1, 1200).Select(n => n == 600 ? "changed" : $"line {n}"));
            Directory.CreateDirectory(Path.Combine(ui.RepoFolder, "many"));
            foreach (var n in Enumerable.Range(0, DiffScopes.MaxFiles))
            {
                File.WriteAllText(Path.Combine(ui.RepoFolder, "many", $"f{n:000}.txt"), $"file {n}");
            }

            await GitAsync(ui.RepoFolder, "add", ".");
            await GitAsync(ui.RepoFolder, "-c", "user.name=t", "-c", "user.email=t@t", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "work");
            var folder = Autopilot.Core.Local.ProjectPaths.RunFolder(ui.RepoFolder, "5", ui.Workspace.ProjectFolder("demo"));
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, AutopilotPipeline.BaseFileName), baseCommit);
            var api = $"/api/projects/demo/runs/{runId}";

            // More than 100 files: the first answer has the files and their counts, and no line and no raw text.
            var (status, list) = await ui.GetAsync($"{api}/diff");
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.True(list.GetProperty("large").GetBoolean());
            Assert.Equal(string.Empty, list.GetProperty("diff").GetString());
            var files = list.GetProperty("files").EnumerateArray().ToList();
            Assert.Equal(DiffScopes.MaxFiles + 1, files.Count);
            Assert.All(files, f => Assert.Equal(0, f.GetProperty("hunks").GetArrayLength()));
            Assert.Equal(1, files.Single(f => f.GetProperty("path").GetString() == "long.txt").GetProperty("added").GetInt32());

            // Opening a file loads only its lines.
            var (fileStatus, one) = await ui.GetAsync($"{api}/diff-file?path=long.txt");
            Assert.Equal(HttpStatusCode.OK, fileStatus);
            Assert.Equal("long.txt", one.GetProperty("path").GetString());
            Assert.Equal(1200, one.GetProperty("newLineCount").GetInt32());
            Assert.Contains(one.GetProperty("hunks").EnumerateArray().SelectMany(h => h.GetProperty("lines").EnumerateArray()), l => l.GetProperty("text").GetString() == "changed");

            // Unchanged lines come from the head commit, at most 500 in one answer.
            var (contextStatus, context) = await ui.GetAsync($"{api}/diff-context?path=long.txt&first=2&last=1000");
            Assert.Equal(HttpStatusCode.OK, contextStatus);
            var lines = context.GetProperty("lines").EnumerateArray().Select(l => l.GetString()).ToList();
            Assert.Equal(DiffScopes.MaxContextLines, lines.Count);
            Assert.Equal("line 2", lines[0]);
            Assert.Equal("line 501", lines[^1]);
            var (_, tail) = await ui.GetAsync($"{api}/diff-context?path=long.txt&first=598&last=602");
            Assert.Equal(["line 598", "line 599", "changed", "line 601", "line 602"], tail.GetProperty("lines").EnumerateArray().Select(l => l.GetString()));

            // A path that is not a file of this change is refused, with no content.
            foreach (var bad in new[] { "outside.txt", "../outside.txt", "many/../outside.txt", "/etc/passwd", "C:/Windows/win.ini", "" })
            {
                foreach (var route in new[] { "diff-file?path=", "diff-context?first=1&last=5&path=" })
                {
                    var (refused, body) = await ui.GetAsync($"{api}/{route}{Uri.EscapeDataString(bad)}");
                    Assert.True(refused is HttpStatusCode.BadRequest or HttpStatusCode.NotFound, $"{route}{bad}: {refused}");
                    Assert.False(body.TryGetProperty("lines", out _) || body.TryGetProperty("hunks", out _));
                }
            }
        }
        finally
        {
            foreach (var f in Directory.GetFiles(Path.Combine(ui.RepoFolder, ".git"), "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(f, FileAttributes.Normal);
            }
        }
    }

    [Fact]
    public async Task A_change_of_more_than_5000_lines_lists_its_files_only_and_a_read_for_an_older_commit_of_the_branch_is_refused()
    {
        var (ui, runId) = await WithRunAsync();
        await using var owned = ui;
        try
        {
            await GitAsync(ui.RepoFolder, "init", "-q", "-b", "main");
            var baseCommit = await CommitAsync(ui.RepoFolder, "root.txt");
            await GitAsync(ui.RepoFolder, "checkout", "-q", "-b", "autopilot/5");
            var folder = Autopilot.Core.Local.ProjectPaths.RunFolder(ui.RepoFolder, "5", ui.Workspace.ProjectFolder("demo"));
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, AutopilotPipeline.BaseFileName), baseCommit);
            // Git on Windows cannot have a colon in a file name, so the file with one is written into the index only.
            File.WriteAllText(Path.Combine(ui.RepoFolder, "step.txt"), "step");
            await GitAsync(ui.RepoFolder, "add", "step.txt");
            await GitAsync(ui.RepoFolder, "-c", "core.protectNTFS=false", "update-index", "--add", "--cacheinfo", $"100644,{await BlobAsync(ui.RepoFolder, "step.txt")},notes/a:b.txt");
            await GitAsync(ui.RepoFolder, "-c", "user.name=t", "-c", "user.email=t@t", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "step");
            var step = (await Autopilot.Core.Process.ProcessRunner.RunAsync("git", ["rev-parse", "HEAD"], ui.RepoFolder)).StandardOutput.Trim();
            await DiffScopes.RecordAsync(folder, DiffScopes.Implement, step);
            foreach (var n in Enumerable.Range(1, 3))
            {
                File.WriteAllLines(Path.Combine(ui.RepoFolder, $"many{n}.txt"), Enumerable.Repeat("x", 1700));
            }

            await GitAsync(ui.RepoFolder, "add", "many1.txt", "many2.txt", "many3.txt");
            var head = await CommitAsync(ui.RepoFolder, "last.txt");
            var api = $"/api/projects/demo/runs/{runId}";

            // Six files only, but more than 5,000 changed lines.
            var (status, list) = await ui.GetAsync($"{api}/diff");
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.True(list.GetProperty("large").GetBoolean());
            Assert.Equal(string.Empty, list.GetProperty("diff").GetString());
            Assert.Equal(6, list.GetProperty("files").GetArrayLength());
            Assert.All(list.GetProperty("files").EnumerateArray(), f => Assert.Equal(0, f.GetProperty("hunks").GetArrayLength()));
            Assert.Equal(head, list.GetProperty("head").GetString());

            // A file of a step scope: only what that step changed can be read there.
            Assert.Equal(HttpStatusCode.OK, (await ui.GetAsync($"{api}/diff-file?scope=implement&path=step.txt&head={head}")).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await ui.GetAsync($"{api}/diff-file?scope=implement&path=many1.txt&head={head}")).Status);

            // A colon inside a name is legal in git; only a drive letter in front is refused.
            Assert.Equal(HttpStatusCode.OK, (await ui.GetAsync($"{api}/diff-file?path=notes%2Fa%3Ab.txt")).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await ui.GetAsync($"{api}/diff-file?path=notes%2Fa%3Ac.txt")).Status);
            Assert.Equal(HttpStatusCode.BadRequest, (await ui.GetAsync($"{api}/diff-file?path=C%3Ab.txt")).Status);

            // Another commit, a name of the same commit, an option and an empty value are all not the commit of the page.
            foreach (var other in new[] { step, "autopilot/5", "HEAD", "--output=x", head[..12], head.ToUpperInvariant() + "0", "" })
            {
                foreach (var route in new[] { "diff-file?path=many1.txt", "diff-context?path=many1.txt&first=1&last=5" })
                {
                    var (moved, body) = await ui.GetAsync($"{api}/{route}&head={Uri.EscapeDataString(other)}");
                    Assert.Equal(HttpStatusCode.Conflict, moved);
                    Assert.Contains("Reload the change", body.GetProperty("error").GetString());
                    Assert.False(body.TryGetProperty("lines", out _) || body.TryGetProperty("hunks", out _));
                }
            }

            var (same, lines) = await ui.GetAsync($"{api}/diff-context?path=many1.txt&first=1&last=5&head={head}");
            Assert.Equal(HttpStatusCode.OK, same);
            Assert.Equal(5, lines.GetProperty("lines").GetArrayLength());
        }
        finally
        {
            foreach (var f in Directory.GetFiles(Path.Combine(ui.RepoFolder, ".git"), "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(f, FileAttributes.Normal);
            }
        }
    }

    private static async Task<string> BlobAsync(string folder, string file) =>
        (await Autopilot.Core.Process.ProcessRunner.RunAsync("git", ["rev-parse", ":" + file], folder)).StandardOutput.Trim();

    private static async Task GitAsync(string folder, params string[] args) =>
        Assert.Equal(0, (await Autopilot.Core.Process.ProcessRunner.RunAsync("git", args, folder)).ExitCode);

    private static async Task<string> CommitAsync(string folder, string file)
    {
        File.WriteAllText(Path.Combine(folder, file), file);
        await GitAsync(folder, "add", file);
        await GitAsync(folder, "-c", "user.name=t", "-c", "user.email=t@t", "-c", "commit.gpgsign=false", "commit", "-q", "-m", file);
        var head = await Autopilot.Core.Process.ProcessRunner.RunAsync("git", ["rev-parse", "HEAD"], folder);
        return head.StandardOutput.Trim();
    }

    [Fact]
    public async Task A_branch_that_cannot_be_read_gives_an_error_message_and_not_an_empty_list()
    {
        var (ui, runId) = await WithRunAsync();
        await using var owned = ui;

        var (status, body) = await ui.GetAsync($"/api/projects/demo/runs/{runId}/diff-lines");

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("cannot be read", body.GetProperty("error").GetString());
        Assert.False(body.TryGetProperty("files", out _));
    }
}
