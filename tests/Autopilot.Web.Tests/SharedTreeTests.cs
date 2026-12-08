using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>The shared tree component (js/tree.js + .tree-* CSS) used by the Tasks page.</summary>
public sealed class SharedTreeTests
{
    private static string Wwwroot(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var path = Path.Combine(dir.FullName, "src", "Autopilot.Web", "wwwroot", relative);
            if (File.Exists(path)) return File.ReadAllText(path);
            dir = dir.Parent;
        }

        throw new FileNotFoundException(relative);
    }

    private static string Rule(string css, string selector) =>
        Regex.Match(css, @"^" + Regex.Escape(selector) + @" \{([^}]*)\}", RegexOptions.Multiline).Groups[1].Value;

    [Fact]
    public void Row_anatomy_task_is_handle_icon_title_dot_and_group_is_handle_chevron_folder_title_count()
    {
        var js = Wwwroot("js/tree.js");
        var group = js[js.IndexOf("if (isGroup) {", StringComparison.Ordinal)..js.IndexOf("} else {", StringComparison.Ordinal)];
        var order = new[] { "handle,", "class: 'tree-chevron'", "icon('folder')", "class: 'tree-title'", "class: 'tree-count'" };
        AssertInOrder(group, order);
        var task = js[js.IndexOf("class: 'tree-row tree-task'", StringComparison.Ordinal)..];
        AssertInOrder(task, ["handle,", "icon('task')", "class: 'tree-title'", "class: `tree-dot ${dotClass(node.status)}`"]);
        Assert.Matches(@"\.tree-title \{[^}]*text-overflow: ellipsis[^}]*white-space: nowrap", Wwwroot("app.css"));
    }

    private static void AssertInOrder(string text, string[] parts)
    {
        var at = 0;
        foreach (var part in parts)
        {
            var i = text.IndexOf(part, at, StringComparison.Ordinal);
            Assert.True(i >= 0, $"'{part}' missing or out of order");
            at = i + part.Length;
        }
    }

    [Fact]
    public void State_dots_map_done_green_working_accent_needs_a_person_amber_and_not_started_grey_and_parked_depends_are_tags()
    {
        var js = Wwwroot("js/tree.js");
        Assert.Contains("case 'done': return 'dot-done'", js);
        Assert.Contains("case 'in progress': return 'dot-working'", js);
        Assert.Contains("case 'needs you': return 'dot-needs'", js);
        Assert.Contains("default: return 'dot-idle'", js);
        Assert.Contains("tag-parked", js);
        Assert.Contains("tag-depends", js);
        var css = Wwwroot("app.css");
        Assert.Contains("var(--green)", Rule(css, ".tree-dot.dot-done"));
        Assert.Contains("var(--blue)", Rule(css, ".tree-dot.dot-working"));
        Assert.Contains("var(--amber-text)", Rule(css, ".tree-dot.dot-needs"));
        Assert.Contains("var(--track)", Rule(css, ".tree-dot.dot-idle"));
    }

    [Fact]
    public void Expand_and_collapse_is_saved_in_local_storage_and_restored_on_the_next_render()
    {
        var js = Wwwroot("js/tree.js");
        Assert.Contains("storage?.getItem(storageKey)", js);
        Assert.Contains("storage?.setItem(storageKey, JSON.stringify([...closed]))", js);
        Assert.Contains("expanded.set(node.id, !open)", js);
        Assert.Contains("const open = isGroup ? expanded.get(node.id) : false", js);
        Assert.Contains("expandedStore(`autopilot.tasks.tree.${key}`)", Wwwroot("js/tasks.js"));
    }

    [Fact]
    public void Dropping_a_task_or_group_on_a_group_or_the_root_posts_to_the_parent_endpoint_and_the_row_menu_has_Move()
    {
        var tree = Wwwroot("js/tree.js");
        Assert.Contains("onMove(id, node.id)", tree);            // drop on a group
        Assert.Contains("onMove(id, null)", tree);               // drop on the root
        Assert.Contains("draggable: 'true'", tree);              // tasks and groups both
        Assert.Contains("value: 'root'", tree);
        Assert.Contains("class: 'tree-menu-btn'", tree);
        Assert.Contains("title: 'Move'", tree);
        // The Tasks page draws its own table (task 436); a row dropped on a group row moves there through the same endpoint.
        var tasks = Wwwroot("js/tasks.js");
        Assert.Contains("onMove: tree && data.localTasks ? (id, parentId) => moveTo([id], parentId) : null", tasks);
        Assert.Contains("/parent`, { parentId }", tasks);
        Assert.Contains("canMoveTo(nodes, moved, node.id)) onMove(moved, node.id)", Wwwroot("js/tasks-table.js"));
    }

    [Fact]
    public void Legend_row_shows_the_dot_meanings_above_the_rows()
    {
        var js = Wwwroot("js/tree.js");
        Assert.Contains("'TREE'", js);
        foreach (var label in new[] { "'done'", "'working'", "'needs a person'", "'not started'" }) Assert.Contains(label, js);
        Assert.True(js.IndexOf("legendRow(opts.legendItems)", StringComparison.Ordinal) < js.IndexOf("box.append(rows, root)", StringComparison.Ordinal));
    }

    [Fact]
    public void Css_indent_is_18px_rows_32_and_44_on_touch_selected_has_accent_bar_and_tokens_only()
    {
        var css = Wwwroot("app.css");
        Assert.Contains("--tree-indent: 18px", Rule(css, ".tree"));
        Assert.Contains("font-size: var(--fs-body)", Rule(css, ".tree"));
        Assert.Contains("height: var(--h-control)", Rule(css, ".tree-row"));
        Assert.Contains("var(--depth, 0) * var(--tree-indent)", Rule(css, ".tree-row"));
        Assert.Contains("var(--line)", Rule(css, ".tree-row::before"));
        Assert.Matches(@"--h-control:\s*32px", css);
        Assert.Matches(@"--h-touch:\s*44px", css);
        Assert.Matches(@"--fs-body:\s*13px", css);
        Assert.Matches(@"@media \(hover: none\), \(pointer: coarse\) \{\s*\.tree-row \{[^}]*height: var\(--h-touch\)", css);
        var selected = Rule(css, ".tree-row.selected");
        Assert.Contains("border-left-color: var(--blue)", selected);
        Assert.Contains("background: var(--sel)", selected);
    }

    [Fact]
    public void Tree_stays_one_shared_module_and_the_tasks_table_reuses_its_helpers_without_a_copy()
    {
        // Since task 436 the Tasks page is a table (tasks-table.js); it takes the remembered expand state and the move rule from tree.js.
        var tasks = Wwwroot("js/tasks.js");
        var table = Wwwroot("js/tasks-table.js");
        Assert.Contains("import { expandedStore, findNode, isUngrouped } from './tree.js'", tasks);
        Assert.Contains("import { canMoveTo, isUngrouped, foldKey } from './tree.js'", table);
        Assert.DoesNotContain("class: 'tree-row", tasks + table);
        Assert.DoesNotContain("function canMoveTo", table);
        Assert.Contains("export function renderTree", Wwwroot("js/tree.js"));
    }
}
