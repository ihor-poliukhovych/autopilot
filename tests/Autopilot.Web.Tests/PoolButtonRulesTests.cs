using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>Task 771: the Pool page uses the .bt action rules; the old button classes are gone from pool.js.</summary>
public sealed class PoolButtonRulesTests
{
    private static string Pool => File.ReadAllText(WwwrootFiles.FullPath("js/pool.js"));

    [Fact]
    public void Pool_js_has_no_old_button_classes()
    {
        var pool = Pool;
        foreach (Match m in Regex.Matches(pool, @"class: ('[^']*'|\([^)]*\)|""[^""]*"")"))
        {
            var words = Regex.Matches(m.Value, @"[A-Za-z][\w-]*").Select(x => x.Value).Skip(1).ToHashSet();
            foreach (var old in new[] { "link", "lnk", "btn", "outline", "sm", "primary" })
                Assert.False(words.Contains(old), $"pool.js still uses class '{old}': {m.Value}");
        }
        Assert.DoesNotContain("signInButton('sm')", pool);
        Assert.DoesNotContain("Triage again", pool);
        Assert.Contains("signInButton(cls, x.label", pool); // the one Sign in is the state line's step (#858)
    }

    [Fact]
    public void A_queue_row_has_one_bt_action_labelled_Put_back_Triage_or_Re_triage()
    {
        var pool = Pool;
        Assert.Equal(3, Regex.Matches(pool, "'data-part': 'pool-q-action'").Count); // Put back, Triage, Answer ↗ (#858)
        Assert.Contains("class: 'bt pool-putback'", pool);
        Assert.Contains("class: 'bt pool-triage'", pool);
        Assert.Contains("v.again ? 'Re-triage' : 'Triage'", pool);
        Assert.Contains("'Put back'", pool);
    }

    [Theory]
    [InlineData("{ id: '1', readiness: 'ready' }", "{ state: 'running' }", "null", "none")]
    [InlineData("{ id: '1', readiness: 'ready' }", "null", "null", "none")]
    [InlineData("{ id: '1', readiness: 'ready' }", "{ state: 'interrupted' }", "null", "Put back")]
    [InlineData("{ id: '1', readiness: 'not triaged' }", "null", "null", "Triage")]
    [InlineData("{ id: '1', readiness: 'stale' }", "null", "null", "Re-triage")]
    [InlineData("{ id: '1', readiness: 'triage failed' }", "null", "null", "Re-triage")]
    [InlineData("{ id: '1', readiness: 'parked' }", "null", "{ group: 'you', code: 'not-triaged', waitsFor: null, text: 'x' }", "Triage")]
    [InlineData("{ id: '1', readiness: 'parked' }", "null", "{ group: 'you', code: 'owner-only', waitsFor: null, text: 'x' }", "Answer")]
    public void Each_queue_row_shows_at_most_one_action_labelled_Put_back_Triage_or_Re_triage(string row, string slot, string wait, string label)
    {
        // The row view carries one action; pool.js draws one button for it, with this label (and none for null).
        var view = PoolPageLookTests.EvalPublic("(() => { const v = m.queueRowView(" + row + ", " + slot + ", " + wait
            + "); return v.action === 'putback' ? 'Put back' : v.action === 'triage' ? (v.again ? 'Re-triage' : 'Triage') : v.action === 'answer' ? 'Answer' : 'none'; })()");
        if (view is null) return;
        Assert.Equal(label, view.Value.GetString());
        Assert.Single(Regex.Matches(Pool, @"v\.action === 'putback'"));
    }

    [Fact]
    public void The_header_draws_one_step_from_the_state_line_and_no_separate_pause_blocks()
    {
        // #858: the state line (poolStateLine) gives the one step; the old "Resume now" blocks and the second run button are gone.
        var pool = Pool;
        Assert.Contains("poolStateLine(status, {", pool);
        Assert.Contains("const cls = x.kind === 'p' ? 'bt p' : 'bt';", pool);
        Assert.DoesNotContain("'Resume now')", pool);
        Assert.DoesNotContain("resumeShown", pool);
        Assert.DoesNotContain("pool-pause", pool);
        Assert.DoesNotContain("'Pause pool'", pool);
    }

    [Fact]
    public void Settings_and_Add_tasks_are_plain_anchors_with_an_href_and_no_button_class()
    {
        var pool = Pool;
        Assert.Contains("h('a', { href: `#/p/${encodeURIComponent(key)}/settings`, 'data-action': x.action }, x.label)", pool);
        Assert.Contains("h('a', { href: `#/p/${encodeURIComponent(key)}/tasks` }, 'Add tasks')", pool);
    }

    [Fact]
    public void Text_actions_are_bt_g()
    {
        var pool = Pool;
        Assert.Contains("class: 'bt g why'", pool);
        Assert.Contains("class: 'bt g', 'data-part': 'pool-change'", pool);
        Assert.Contains("class: 'bt g', onclick: () => { showAllRows = true;", pool);
        Assert.Contains("class: 'bt g', onclick: () => { showAllRows = false;", pool);
        Assert.Contains("class: 'bt g', onclick: () => { showAllEvents", pool);
        Assert.Contains("'chip pool-q-filter'", pool);
    }
}
