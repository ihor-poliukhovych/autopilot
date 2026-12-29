namespace Autopilot.Core.Tests.Conventions;

/// <summary>
/// The comment rules of CONTRIBUTING.md ("Code rules") for src/Autopilot.Web: a task number is never a comment's
/// explanation, and no <c>catch</c> is empty without a reason.
/// </summary>
[Trait("Category", "Convention")]
public sealed class WebCommentConventionTests
{
    private const string Folder = "src/Autopilot.Web";

    // Exact words of a comment that may hold a task number. The list only shrinks.
    private static readonly (string File, string Marker, string Reason)[] Exceptions =
    [
        ("src/Autopilot.Web/wwwroot/app.css", "/* Pipeline choice (task 459)", "PipelineChoiceTests reads the block from this marker"),
        ("src/Autopilot.Web/wwwroot/app.css", "/* Tasks page head (task 436)", "CompactTasksPageTests reads the block from this marker"),
        ("src/Autopilot.Web/wwwroot/app.css", "/* Acceptance tests (task 601)", "AcceptanceTestsUiTests reads the block from this marker"),
        ("src/Autopilot.Web/PoolViews.cs", "\"auto-start after task 7 was queued\"", "an example of the text the property holds"),
    ];

    [Fact]
    public void Web_comments_cite_no_bare_task_number_and_no_catch_is_empty_without_a_reason()
    {
        var root = RepositoryRoot();
        var findings = new List<string>();
        foreach (var file in new[] { "*.cs", "*.js", "*.css" }
            .SelectMany(pattern => Directory.EnumerateFiles(Path.Combine(root, Folder), pattern, SearchOption.AllDirectories))
            .Order(StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.Split('/').Any(p => p is "bin" or "obj"))
            {
                continue;
            }

            var source = File.ReadAllText(file);
            foreach (var (_, marker, _) in Exceptions.Where(e => e.File == relative))
            {
                source = source.Replace(marker, string.Concat(marker.Where(c => !char.IsAsciiDigit(c))), StringComparison.Ordinal);
            }

            findings.AddRange(WebSourceScanner.Scan(source, Path.GetExtension(file)).Select(f => $"{relative}:{f.Line}: {f.Problem}"));
        }

        Assert.True(findings.Count == 0, "Say in the comment why, without the task number (CONTRIBUTING.md, \"Code rules\"):\n" + string.Join('\n', findings));
    }

    // Core folders whose comments are done; a later slice adds the next folder. Gate, PromptLibrary.cs, Auth files and
    // Workspace/Migrations are never scanned: they are not part of this change.
    private static readonly string[] CoreFoldersDone = 
    [
        "src/Autopilot.Core/Pool",
        "src/Autopilot.Core/Pipeline",
        "src/Autopilot.Core/Runs",
        "src/Autopilot.Core/Facts",
        "src/Autopilot.Core/Config",
    ];

    [Fact]
    public void Core_comments_of_the_folders_done_cite_no_bare_task_number_and_no_catch_is_empty_without_a_reason()
    {
        var root = RepositoryRoot();
        var findings = new List<string>();
        foreach (var file in CoreFoldersDone
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(root, folder), "*.cs", SearchOption.AllDirectories))
            .Order(StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.Split('/').Any(p => p is "bin" or "obj" or "Gate" or "Migrations") || Path.GetFileName(file) is "PromptLibrary.cs" || file.Contains("Auth"))
            {
                continue;
            }

            findings.AddRange(WebSourceScanner.Scan(File.ReadAllText(file), ".cs").Select(f => $"{relative}:{f.Line}: {f.Problem}"));
        }

        Assert.True(findings.Count == 0, "Say in the comment why, without the task number (CONTRIBUTING.md, \"Code rules\"):\n" + string.Join('\n', findings));
    }

    [Fact]
    public void Every_listed_exception_is_still_in_its_file()
    {
        var root = RepositoryRoot();

        Assert.All(Exceptions, e => Assert.Contains(e.Marker, File.ReadAllText(Path.Combine(root, e.File)), StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(".cs", "int a;\n// The list (task 12) is cached.", 2)]
    [InlineData(".cs", "/// <summary>The list.\n/// Kept as before #582.</summary>", 2)]
    [InlineData(".js", "let a; // the toast (#495) says it", 1)]
    [InlineData(".js", "/**\n * Task 663: a pause holds.\n */", 2)]
    [InlineData(".js", "const u = `a ${b /* tasks 627, 630 */}`;", 1)]
    [InlineData(".css", "a { }\n/* #857: the counters are a filter. */", 2)]
    [InlineData(".cs", "try { } catch (IOException) { }", 1)]
    [InlineData(".cs", "try { }\ncatch (Exception ex) when (ex is not (A or B))\n{\n}", 2)]
    [InlineData(".js", "try { a(); } catch {}", 1)]
    [InlineData(".js", "load().catch(() => {});", 1)]
    [InlineData(".js", "// Loads.\n\nget(u).then(x => {\n  a(x);\n}).catch(() => {});", 5)]
    public void A_bare_task_number_or_a_silent_catch_is_reported_with_its_line(string extension, string source, int line)
    {
        var finding = Assert.Single(WebSourceScanner.Scan(source, extension));

        Assert.Equal(line, finding.Line);
    }

    [Theory]
    [InlineData(".css", "/* The accent is #123 (dark: #456789), see page.html#12 and docs/design/task-675-mockup.html. */")]
    [InlineData(".css", "a { content: \"(task 12)\"; }")]
    [InlineData(".cs", "// See https://github.com/owner/repo/issues/924 and ADR 0147 (D-032).")]
    [InlineData(".cs", "var a = \"// (task 12) catch { }\"; var b = @\"x\"\" (#5)\"; var c = $\"{d}(#6)\"; var e = \"\"\"\n  // before #7\n  \"\"\";")]
    [InlineData(".js", "const a = '(#5)', b = `catch {} // task 9 ${c}`, r = /\\/\\/ \\(#5\\) catch {}/;")]
    [InlineData(".js", "try { a(); } catch { /* storage may be off */ }")]
    [InlineData(".js", "try { a(); } catch {\n  // Storage may be off.\n}")]
    [InlineData(".js", "// A failed read keeps what is shown.\nload().catch(() => {});")]
    [InlineData(".js", "// The badge is optional.\nget(u).then(x => {\n  a(x);\n}).catch(() => {});")]
    [InlineData(".js", "load().catch(() => null);")]
    public void Literals_colours_addresses_and_explained_catches_are_not_reported(string extension, string source) =>
        Assert.Empty(WebSourceScanner.Scan(source, extension));

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (folder.EnumerateFiles("*.sln").Any() || folder.EnumerateFiles("*.slnx").Any())
            {
                return folder.FullName;
            }
        }

        throw new InvalidOperationException("No solution file above " + AppContext.BaseDirectory);
    }
}
