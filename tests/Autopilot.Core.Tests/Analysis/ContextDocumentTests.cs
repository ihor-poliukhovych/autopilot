using System.Text.Json;
using Autopilot.Core.Analysis;
using Autopilot.Core.Process;

namespace Autopilot.Core.Tests.Analysis;

/// <summary>Rule documents are found on the base commit, with imports one level deep, a size and a preview.</summary>
public sealed class ContextDocumentTests
{
    /// <summary>An index of the files of <paramref name="commit"/>, listed the way the analyzer lists them.</summary>
    private static FolderIndex CommitIndex(AnalyzerFolder folder, string commit = "HEAD")
    {
        var list = ProcessRunner.RunAsync("git", ["ls-tree", "-r", "-t", "-l", "-z", commit], folder.Root).GetAwaiter().GetResult();
        Assert.True(list.Succeeded, list.StandardError);
        return FolderIndex.FromCommit(folder.Root, commit, list.StandardOutput);
    }

    private static AnalyzerFolder Committed(params (string Path, string Content)[] files)
    {
        var folder = new AnalyzerFolder();
        foreach (var (path, content) in files)
        {
            folder.File(path, content);
        }

        return folder.Git("init", "-q", "-b", "main").Git("add", "-A").Git("commit", "-q", "-m", "start");
    }

    [Theory]
    [InlineData("CLAUDE.md", "CLAUDE.md")]
    [InlineData("AGENTS.md", "AGENTS.md")]
    [InlineData("packages/web/CLAUDE.md", "packages/web/CLAUDE.md")]
    [InlineData("packages/web/AGENTS.md", "packages/web/AGENTS.md")]
    [InlineData(".claude/rules/style.md", ".claude/rules")]
    [InlineData(".github/copilot-instructions.md", ".github/copilot-instructions.md")]
    [InlineData(".github/instructions/react.instructions.md", ".github/instructions")]
    [InlineData(".cursorrules", ".cursorrules")]
    [InlineData(".cursor/rules/style.mdc", ".cursor/rules")]
    [InlineData(".windsurfrules", ".windsurfrules")]
    [InlineData(".windsurf/rules/style.md", ".windsurf/rules")]
    [InlineData(".clinerules", ".clinerules")]
    [InlineData(".clinerules/style.md", ".clinerules")]
    public void Each_rules_pattern_is_found_on_the_base_commit(string file, string expected)
    {
        using var folder = Committed((file, "Run the checks before pushing.\n"), ("src/a.ts", "x"));

        var found = PathSuggester.Context(CommitIndex(folder), []);

        var document = Assert.Single(found, d => d.Value == expected);
        Assert.False(string.IsNullOrWhiteSpace(document.Evidence));
        Assert.Null(document.ImportedBy);
    }

    [Fact]
    public void Rules_files_inside_the_claude_folder_are_not_listed_as_sub_project_rules()
    {
        using var folder = Committed((".claude/agents/CLAUDE.md", "agent"), (".claude/AGENTS.md", "agent"), ("src/a.ts", "x"));

        var found = PathSuggester.Context(CommitIndex(folder), []);

        Assert.DoesNotContain(found, d => d.Value.StartsWith(".claude/", StringComparison.Ordinal));
    }

    [Fact]
    public void A_rules_file_on_the_base_commit_but_not_in_the_working_tree_or_the_stale_local_branch_is_found()
    {
        using var folder = Committed(("src/a.ts", "x"));
        folder.File("CLAUDE.md", "Branch names: feature/<id>-<slug>.\n").Git("add", "-A").Git("commit", "-q", "-m", "rules")
            .Git("update-ref", "refs/remotes/origin/main", "HEAD").Git("reset", "-q", "--hard", "HEAD~1");
        Assert.False(File.Exists(Path.Combine(folder.Root, "CLAUDE.md")));

        var fromWorkingTree = PathSuggester.Context(FolderIndex.Build(folder.Root), []);
        var fromLocalBranch = PathSuggester.Context(CommitIndex(folder, "main"), []);
        var fromBase = PathSuggester.Context(CommitIndex(folder, "origin/main"), []);

        Assert.DoesNotContain(fromWorkingTree, d => d.Value == "CLAUDE.md");
        Assert.DoesNotContain(fromLocalBranch, d => d.Value == "CLAUDE.md");
        var document = Assert.Single(fromBase, d => d.Value == "CLAUDE.md");
        Assert.Equal("Branch names: feature/<id>-<slug>.", document.Preview);
        Assert.Equal("Branch names: feature/<id>-<slug>.\n".Length, document.Size);
    }

    [Fact]
    public void Imports_of_a_rules_document_are_listed_one_level_deep_with_the_importing_file_as_evidence()
    {
        using var folder = Committed(
            ("CLAUDE.md", "# Rules\nSee @docs/agent/branching.md for branch names.\n"),
            ("docs/agent/branching.md", "Branch names: feature/x\n@docs/agent/deep.md\n@deep.md\n"),
            ("docs/agent/deep.md", "too deep\n"),
            ("src/a.ts", "x"));

        var found = PathSuggester.Context(CommitIndex(folder), []);

        var imported = Assert.Single(found, d => d.Value == "docs/agent/branching.md");
        Assert.Equal("CLAUDE.md", imported.ImportedBy);
        Assert.Contains("imported by CLAUDE.md", imported.Evidence, StringComparison.Ordinal);
        Assert.Equal("Branch names: feature/x\n@docs/agent/deep.md\n@deep.md", imported.Preview);
        Assert.DoesNotContain(found, d => d.Value == "docs/agent/deep.md");
        Assert.Equal(["CLAUDE.md", "docs/agent/branching.md"], found.Select(d => d.Value).ToArray());
    }

    [Fact]
    public void Each_document_has_its_size_and_a_preview_cut_to_the_first_lines_and_a_fixed_length()
    {
        var many = string.Join('\n', Enumerable.Range(1, 12).Select(i => $"Rule {i}.")) + "\n";
        var longLine = new string('x', PathSuggester.PreviewChars + 50) + "\n";
        using var folder = Committed(("CLAUDE.md", many), ("AGENTS.md", longLine), ("src/a.ts", "x"));

        var found = PathSuggester.Context(CommitIndex(folder), []).ToDictionary(d => d.Value);

        Assert.Equal(many.Length, found["CLAUDE.md"].Size);
        Assert.Equal(string.Join('\n', Enumerable.Range(1, PathSuggester.PreviewLines).Select(i => $"Rule {i}.")), found["CLAUDE.md"].Preview);
        Assert.Equal(longLine.Length, found["AGENTS.md"].Size);
        Assert.Equal(new string('x', PathSuggester.PreviewChars) + "...", found["AGENTS.md"].Preview);
    }

    [Fact]
    public async Task The_size_and_preview_appear_in_the_analysis_result()
    {
        using var folder = Committed(("CLAUDE.md", "Run npm test before pushing.\n"), ("package.json", """{ "scripts": { "build": "vite build" } }"""));

        var a = await folder.AnalyzeAsync();

        var document = Assert.Single(a.Context, d => d.Value == "CLAUDE.md");
        Assert.Equal("Run npm test before pushing.\n".Length, document.Size);
        Assert.Equal("Run npm test before pushing.", document.Preview);
        using var json = JsonDocument.Parse(a.ToJson());
        var entry = json.RootElement.GetProperty("context").EnumerateArray().Single(e => e.GetProperty("value").GetString() == "CLAUDE.md");
        Assert.Equal(document.Size, entry.GetProperty("size").GetInt64());
        Assert.Equal("Run npm test before pushing.", entry.GetProperty("preview").GetString());
    }

    [Fact]
    public async Task Detected_rules_documents_are_not_put_into_the_suggested_context_list()
    {
        using var folder = Committed(("CLAUDE.md", "rules"), ("AGENTS.md", "rules"), ("package.json", """{ "scripts": { "build": "vite build" } }"""));

        var a = await folder.AnalyzeAsync();
        var config = AnalysisApplier.ToConfig(a);

        Assert.Contains(a.Context, d => d.Value == "CLAUDE.md");
        Assert.Empty(config.Context);
    }
}
