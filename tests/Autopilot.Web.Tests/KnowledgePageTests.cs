using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// Runs the real Knowledge page modules in Node against a small fake DOM and fake fetch
/// (tests/Autopilot.Web.Tests/js/kb-harness.mjs). Without Node the checks cannot run and each test returns.
/// </summary>
public sealed class KnowledgePageTests
{
    internal static string Find(params string[] relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var path = Path.Combine([dir.FullName, .. relative]);
            if (File.Exists(path) || Directory.Exists(path)) return path;
            dir = dir.Parent;
        }

        throw new FileNotFoundException(Path.Combine(relative));
    }

    internal static JsonElement? Run(string scenario)
    {
        var harness = Find("tests", "Autopilot.Web.Tests", "js", "kb-harness.mjs");
        var js = Find("src", "Autopilot.Web", "wwwroot", "js");
        var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { harness, scenario, js }) info.ArgumentList.Add(arg);
        Process process;
        try { process = Process.Start(info)!; }
        catch (Win32Exception) { return null; }
        using (process)
        {
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, error.Result);
            return JsonDocument.Parse(output).RootElement.Clone();
        }
    }

    internal static string[] Strings(JsonElement e) => [.. e.EnumerateArray().Select(x => x.GetString() ?? "")];

    [Fact]
    public void The_tree_groups_entries_by_kind_with_counts_and_keeps_the_proposals_on_the_right()
    {
        if (Run("tree") is not { } r) return;
        Assert.Equal("app-layout kb-layout", r.GetProperty("layout").GetString());
        Assert.Equal("5 entries", r.GetProperty("count").GetString());
        Assert.Equal(["G:Rules", "E:Build steps", "E:Coding style", "G:Glossary", "E:Words we use", "G:Decisions (ADR)", "E:Store tasks as files", "G:Notes", "E:Scratch"],
            Strings(r.GetProperty("rows")));
        Assert.Equal(["2", "1", "1", "1"], Strings(r.GetProperty("groupCounts")));
        Assert.Equal(["code", "style"], Strings(r.GetProperty("tags")));
        Assert.Equal("tree", r.GetProperty("role").GetString());
        Assert.True(r.GetProperty("proposalsShown").GetBoolean());
        Assert.Equal("true", r.GetProperty("proposalsPressed").GetString());
    }

    [Fact]
    public void Picking_a_row_selects_it_changes_the_address_in_place_and_a_closed_group_is_remembered()
    {
        if (Run("select") is not { } r) return;
        Assert.Equal(["docs/knowledge/area/build.md"], Strings(r.GetProperty("selected")));
        Assert.Equal(["docs/knowledge/area/build.md"], Strings(r.GetProperty("ariaSelected")));
        Assert.Equal("#/p/demo/knowledge/docs%2Fknowledge%2Farea%2Fbuild.md", r.GetProperty("address").GetString());
        Assert.Equal(8, r.GetProperty("afterCollapse").GetInt32());
        Assert.Equal(8, r.GetProperty("remembered").GetInt32());
        Assert.Equal("#/p/demo/knowledge", r.GetProperty("proposalsAddress").GetString());
        Assert.Equal(0, r.GetProperty("noneSelected").GetInt32());
    }

    [Fact]
    public void The_route_selects_an_entry_and_proposals_or_nothing_means_no_selection()
    {
        if (Run("route") is not { } r) return;
        Assert.Equal(["docs/adr/0001-storage.md"], Strings(r.GetProperty("selected")));
        Assert.Equal("#/p/demo/knowledge/docs%2Fadr%2F0001-storage.md", r.GetProperty("href").GetString());
        var fromRest = r.GetProperty("fromRest").EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Null ? "(none)" : x.GetString() ?? "").ToArray();
        Assert.Equal(["(none)", "(none)", "docs/knowledge/a.md", "docs/knowledge/a.md"], fromRest);
    }

    [Fact]
    public void An_empty_knowledge_folder_says_where_entries_come_from()
    {
        if (Run("empty") is not { } r) return;
        Assert.Equal("0 entries", r.GetProperty("count").GetString());
        Assert.Contains("docs/knowledge", r.GetProperty("empty").GetString());
    }

    [Fact]
    public void The_reader_shows_title_kind_tags_facts_markdown_and_links_and_opens_linked_entries_in_place()
    {
        if (Run("reader") is not { } r) return;
        var first = r.GetProperty("first");
        Assert.Equal("Coding style", first.GetProperty("title").GetString());
        Assert.Equal("Rules", first.GetProperty("kind").GetString());
        Assert.Equal(["code", "style"], Strings(first.GetProperty("tags")));
        Assert.Equal(["Status", "Updated", "Context"], Strings(first.GetProperty("facts")));
        Assert.Equal("From tasks #12", first.GetProperty("sources").GetString());
        Assert.Equal(["Build steps"], Strings(first.GetProperty("linksTo")));
        Assert.Contains("None.", first.GetProperty("linkedFromEmpty").GetString());
        Assert.True(first.GetProperty("proposalsGone").GetBoolean());
        Assert.True(first.GetProperty("escaped").GetBoolean(), "HTML in the markdown must stay text");
        Assert.True(first.GetProperty("internalLink").GetBoolean(), "a link to a known entry becomes a page address");
        Assert.True(first.GetProperty("missingStaysText").GetBoolean(), "a link to a missing entry stays as written");

        var second = r.GetProperty("second");
        Assert.Equal("Build steps", second.GetProperty("title").GetString());
        Assert.Equal("#/p/demo/knowledge/docs%2Fknowledge%2Farea%2Fbuild.md", second.GetProperty("address").GetString());
        Assert.Equal(["docs/knowledge/area/build.md"], Strings(second.GetProperty("selected")));

        Assert.Contains("Cannot open this entry", r.GetProperty("missing").GetString());
        Assert.Equal(["docs/knowledge/b.md", "docs/knowledge/b.md", "(none)", "(none)", "(none)", "docs/knowledge/my note.md"], Strings(r.GetProperty("resolve")));
        Assert.Equal("docs/knowledge/a.md", r.GetProperty("address").GetString());
    }

    [Fact]
    public void Groups_follow_the_kind_order_and_unknown_kinds_go_last()
    {
        if (Run("group") is not { } r) return;
        Assert.Equal(["rule", "glossary", "adr", "note", "zeta"], Strings(r.GetProperty("kinds")));
        Assert.Equal(["Build steps", "Coding style"], Strings(r.GetProperty("firstRule")));
    }

    [Fact]
    public void The_knowledge_layout_uses_the_340px_left_column_and_stacks_on_narrow_screens()
    {
        var css = WwwrootFiles.Read("app.css");
        Assert.Contains(".kb-layout { --left-col: 340px;", css);
        Assert.Matches(@"@media \(max-width: 900px\) \{\s*\.kb-layout \{ grid-template-columns: minmax\(0, 1fr\);", css);
    }
}
