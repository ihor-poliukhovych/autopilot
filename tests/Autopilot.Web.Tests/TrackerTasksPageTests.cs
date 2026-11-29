using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

public sealed class TrackerTasksPageTests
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
        throw new FileNotFoundException(relative + " not found above " + AppContext.BaseDirectory);
    }

    [Fact]
    public void Tracker_message_is_a_quiet_note_not_a_bad_banner()
    {
        var js = Wwwroot("js/tasks.js");
        var start = js.IndexOf("TRACKER_NOTE.test", StringComparison.Ordinal);
        Assert.True(start > 0);
        var branch = js.Substring(start, js.IndexOf("} else", start, StringComparison.Ordinal) - start);
        Assert.DoesNotContain("banner bad", branch);
        Assert.Contains("task-note", branch);
    }

    [Fact]
    public void Tasks_page_css_has_no_horizontal_overflow_rules()
    {
        var css = Wwwroot("app.css");
        var note = Regex.Match(css, @"\.task-note\s*\{([^}]*)\}").Groups[1].Value;
        Assert.Contains("min-width: 0", note);
        Assert.Contains("max-width: 100%", note);
        Assert.Contains("overflow-wrap: anywhere", note);
        var side = Regex.Match(css, @"\.tasks-layout \.app-left, \.tasks-layout \.app-right\s*\{([^}]*)\}").Groups[1].Value;
        Assert.Contains("min-width: 0", side);
        Assert.Contains("max-width: 100%", side);
        // The page keeps the centred page width like every other page (D-048); only overflow is guarded here.
        Assert.DoesNotMatch(@"main:has\(\.tasks-layout\)\s*\{[^}]*max-width: none", css);
    }

    [Fact]
    public void Selected_tracker_task_without_detail_shows_an_empty_state_saying_what_to_do()
    {
        var js = Wwwroot("js/tasks.js");
        Assert.Contains("Open it in the tracker", js);
        Assert.Contains("add it to the pool from the task list", js);
    }
}
