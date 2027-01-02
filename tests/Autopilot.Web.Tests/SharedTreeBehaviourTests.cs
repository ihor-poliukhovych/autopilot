using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// Runs the real js/tree.js in Node against a tiny fake DOM (tests/Autopilot.Web.Tests/js/tree-harness.mjs) and checks what it did.
/// When Node is not installed the checks cannot run and each test returns without asserting.
/// </summary>
public sealed class SharedTreeBehaviourTests
{
    private static string Find(params string[] relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var path = Path.Combine([dir.FullName, .. relative]);
            if (File.Exists(path)) return path;
            dir = dir.Parent;
        }

        throw new FileNotFoundException(Path.Combine(relative));
    }

    private static JsonElement? Run(string scenario)
    {
        var work = Path.Combine(Path.GetTempPath(), "autopilot-tree-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
            foreach (var name in new[] { "tree.js", "dom.js" })
                File.Copy(Find("src", "Autopilot.Web", "wwwroot", "js", name), Path.Combine(work, name));
            var harness = Path.Combine(work, "tree-harness.mjs");
            File.Copy(Find("tests", "Autopilot.Web.Tests", "js", "tree-harness.mjs"), harness);

            var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8, RedirectStandardError = true, WorkingDirectory = work };
            foreach (var arg in new[] { harness, scenario, work }) info.ArgumentList.Add(arg);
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
        finally
        {
            try { Directory.Delete(work, true); } catch (IOException) { }
        }
    }

    private static string[] Strings(JsonElement e) => [.. e.EnumerateArray().Select(x => x.GetString() ?? "")];

    [Fact]
    public void Row_anatomy_has_the_parts_in_order_and_children_follow_their_group()
    {
        if (Run("anatomy") is not { } r) return;
        Assert.Equal("tree-legend", r.GetProperty("legendFirst").GetString());
        Assert.StartsWith("TREE", r.GetProperty("legend").GetString());
        Assert.Equal(["tree-handle", "tree-chevron", "tree-icon-folder", "tree-title", "tree-count", "tree-menu-btn"], Strings(r.GetProperty("group")));
        Assert.Equal(["tree-handle", "tree-icon-task", "tree-title", "tree-dot", "tree-menu-btn"], Strings(r.GetProperty("task")));
        Assert.Equal("Group one", r.GetProperty("groupTitle").GetString());
        Assert.Equal("1", r.GetProperty("groupCount").GetString());
        Assert.Equal("Task two", r.GetProperty("taskTitle").GetString());
        Assert.Equal("1", r.GetProperty("taskDepth").GetString());
        Assert.Equal(["1", "2"], Strings(r.GetProperty("rowIds")));
    }

    [Fact]
    public void State_dots_map_to_classes_and_parked_and_depends_on_show_as_tags()
    {
        if (Run("dots") is not { } r) return;
        Assert.Equal(["tree-dot dot-done", "tree-dot dot-working", "tree-dot dot-needs", "tree-dot dot-idle", "tree-dot dot-idle"], Strings(r.GetProperty("dots")));
        Assert.Equal(["dot-done", "dot-working", "dot-needs", "dot-idle", "dot-idle"], Strings(r.GetProperty("fn")));
        Assert.Equal("parked", r.GetProperty("parked").GetString());
        Assert.Equal("depends on #3, #4", r.GetProperty("depends").GetString());
        Assert.False(r.GetProperty("plainHasTags").GetBoolean());
    }

    [Fact]
    public void Expand_and_collapse_is_saved_in_local_storage_and_restored_on_the_next_render()
    {
        if (Run("expand") is not { } r) return;
        Assert.Equal(2, r.GetProperty("before").GetInt32());
        Assert.Equal(1, r.GetProperty("collapsed").GetInt32());
        Assert.Equal("[\"1\"]", r.GetProperty("saved").GetString());
        Assert.Equal(1, r.GetProperty("restored").GetInt32());
        Assert.Equal(2, r.GetProperty("afterExpand").GetInt32());
        Assert.Equal("[]", r.GetProperty("savedAfterExpand").GetString());
    }

    [Fact]
    public void Dropping_moves_a_task_into_a_group_or_the_root_but_never_into_itself_or_its_own_descendant()
    {
        if (Run("drop") is not { } r) return;
        var moves = r.GetProperty("moves").EnumerateArray().Select(m => (m[0].GetString(), m[1].ValueKind == JsonValueKind.Null ? (int?)null : m[1].GetInt32())).ToList();
        Assert.Equal([("5", 1), ("4", 2), ("3", null)], moves);
        Assert.True(r.GetProperty("draggable").GetBoolean());
        Assert.Equal("5", r.GetProperty("dragStarted").GetString());
        Assert.Equal([false, false, true, true], r.GetProperty("canMove").EnumerateArray().Select(x => x.GetBoolean()));
    }

    [Fact]
    public void Row_menu_Move_lists_groups_except_the_row_and_its_descendants_and_moves_to_the_top_level()
    {
        if (Run("drop") is not { } r) return;
        Assert.True(r.GetProperty("hasMenuBtn").GetBoolean());
        Assert.Equal(["", "root"], Strings(r.GetProperty("options")));
        var m = r.GetProperty("menuMoves")[0];
        Assert.Equal("1", m[0].GetString());
        Assert.Equal(JsonValueKind.Null, m[1].ValueKind);
    }
}
