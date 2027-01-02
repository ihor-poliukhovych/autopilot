using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// #858: the Pool state line (poolStatus.poolStateLine) says in one sentence whether to press anything and gives at most
/// one step, for every state of docs/design/button-design/page-pool.html.
/// </summary>
public sealed class PoolStateLineTests
{
    private const string Now = "new Date('2026-12-07T14:00:00')";
    private const string Integration = "integration: { enabled: true, baseBranch: 'main', branch: 'integration/x', merges: [{ workItemId: '1' }, { workItemId: '2' }] }";

    // The pool holds 3 tasks unless the status lists its queue.
    private static JsonElement? Line(string status) =>
        PoolPageLookTests.EvalPublic($"(() => {{ const s = {status}; return m.poolStateLine(s, {{ queued: s.queue ? s.queue.length : 3, now: {Now} }}); }})()");

    private static string? Step(JsonElement v) =>
        v.GetProperty("step").ValueKind == JsonValueKind.Null ? null : v.GetProperty("step").GetProperty("label").GetString() + " (" + v.GetProperty("step").GetProperty("kind").GetString() + ")";

    [Theory]
    [InlineData("{ status: 'Running', subStatus: 'Working', busy: true, slots: [{ id: '1', state: 'running' }] }", "running", "", null)]
    [InlineData("{ status: 'Planned', busy: false, queue: [{ id: '1' }, { id: '2' }, { id: '3' }] }", "idle", "Not running · 3 tasks queued", "Run pool (p)")]
    [InlineData("{ status: 'Planned', busy: false, queue: [] }", "empty", "Nothing", "Pick tasks (p)")]
    [InlineData("{ status: 'NeedsPerson', busy: false, waitCounts: { you: 2, otherTask: 0, slot: 0, pool: 0 } }", "needs", "The run waits: 2 tasks need you", "Open the Inbox (2) (p)")]
    [InlineData("{ status: 'ReadyForPerson', busy: false, " + Integration + " }", "ready", "the final PR waits for you", "Open the final PR (draft) (p)")]
    [InlineData("{ status: 'Done', busy: false, timeline: [{ event: 'RunFinished', time: '2026-12-07T05:44:00Z' }] }", "done", "Run finished at", "Run pool (bt)")]
    [InlineData("{ status: 'Paused', busy: false, pause: { reason: 'Paused by a person', retryAt: null, createdAt: '2026-12-07T13:02:00Z' } }", "paused", "Paused by you at", "Resume (p)")]
    [InlineData("{ status: 'Paused', busy: false, pause: { reason: 'Paused by a person, running tasks stopped', stopsRunning: true, retryAt: null } }", "paused", "Paused by you", "Resume (p)")]
    [InlineData("{ status: 'Running', subStatus: 'PausedInfrastructure', busy: true, pause: { reason: 'The build server did not answer.', retryAt: null } }", "infrastructure", "Paused · the build server did not answer · check it, then resume", "Resume (p)")]
    [InlineData("{ status: 'Running', busy: false, pause: { reason: 'Claude Code is not signed in.', accountProblem: true, retryAt: null } }", "signed-out", "Claude is signed out", "Sign in (p)")]
    [InlineData("{ status: 'Running', busy: false, pause: { reason: 'usage', isUsageLimit: true, accountProblem: true, restartScheduled: true, retryAt: '2026-12-07T14:38:00' } }", "usage-limit", "nothing to press · it resumes by itself in 38 min", "Resume now (bt)")]
    [InlineData("{ status: 'Running', busy: false, pause: { reason: 'usage', isUsageLimit: true, accountProblem: true, restartScheduled: false, retryAt: '2026-12-07T14:38:00' } }", "usage-limit", "no start is scheduled", "Resume now (p)")]
    public void Each_state_has_its_sentence_and_at_most_one_step(string status, string state, string words, string? step)
    {
        if (Line(status) is not { } v) return;
        Assert.Equal(state, v.GetProperty("state").GetString());
        Assert.Contains(words, v.GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Equal(step, Step(v));
    }

    [Fact]
    public void A_working_run_shows_Pause_and_has_Pause_now_and_opening_the_draft_in_the_menu()
    {
        if (Line("{ status: 'Running', subStatus: 'Working', busy: true, slots: [{ id: '1', state: 'running' }], " + Integration + " }") is not { } v) return;
        Assert.True(v.GetProperty("pause").GetBoolean());
        Assert.Equal(["pause-now", "open-final-pr"], v.GetProperty("menu").EnumerateArray().Select(x => x.GetProperty("action").GetString()!));
        Assert.True(v.GetProperty("menu")[0].GetProperty("red").GetBoolean());
    }

    [Fact]
    public void An_open_final_PR_is_a_link_with_nothing_else_to_press()
    {
        if (Line("{ status: 'ReadyForPerson', busy: false, integration: { enabled: true, branch: 'integration/x', finalPrUrl: 'https://example.test/pr/9', merges: [{}] } }") is not { } v) return;
        Assert.Null(Step(v));
        Assert.Contains("nothing else to press here", v.GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Equal("https://example.test/pr/9", v.GetProperty("links")[0].GetProperty("href").GetString());
    }

    private const string NowMs = "Date.parse('2026-12-23T10:00:00Z')";
    private const string Ready2 = "{ name: 'second', state: 'ready', lastUse: '2026-12-23T09:58:00Z' }, { name: 'account-1', state: 'ready', lastUse: '2026-12-23T09:59:30Z' }";

    [Theory]
    [InlineData("'running', { loggedIn: true, email: 'me@example.com' }, null", "Claude Code: me@example.com", "quiet")]
    [InlineData("'idle', null, null", "Claude Code account", "quiet")]
    [InlineData("'paused', { loggedIn: false }, []", "Claude Code: signed out", "warn")]
    [InlineData("'idle', { loggedIn: false }, null", "Claude Code: signed out", "warn")]
    [InlineData("'usage-limit', null, null", "Claude Code: at its usage limit", "warn")]
    [InlineData("'running', { loggedIn: true, email: 'me@example.com' }, [{ name: 'default', isDefault: true, state: 'ready', lastUse: '2026-12-23T09:58:00Z' }]", "Claude Code: me@example.com (2 min ago)", "quiet")]
    [InlineData("'signed-out', { loggedIn: true, email: 'me@example.com' }, null", "Claude Code: signed out", "warn")]
    [InlineData("'signed-out', null, [{ name: 'default', isDefault: true, state: 'signed-out' }]", "Claude Code: signed out", "warn")]
    public void The_account_line_of_a_single_sign_in_names_the_account_without_a_button_or_note(string args, string who, string tone)
    {
        if (PoolPageLookTests.EvalPublic($"m.poolAccountLine({args}, {NowMs})") is not { } v) return;
        Assert.Equal(who, v.GetProperty("who").GetString());
        Assert.Equal(tone, v.GetProperty("tone").GetString());
        Assert.Empty(v.GetProperty("again").EnumerateArray());
        Assert.False(v.TryGetProperty("note", out _) || v.TryGetProperty("button", out _));
    }

    [Fact]
    public void The_account_line_lists_every_ready_sign_in_with_its_last_use_and_is_quiet()
    {
        if (PoolPageLookTests.EvalPublic($"m.poolAccountLine('running', {{ loggedIn: true, email: 'me@example.com' }}, [{Ready2}], {NowMs})") is not { } v) return;
        Assert.Equal("quiet", v.GetProperty("tone").GetString());
        Assert.Equal("""[{"name":"second","lastUse":"2 min ago"},{"name":"account-1","lastUse":"just now"}]""", v.GetProperty("ready").GetRawText());
        Assert.Empty(v.GetProperty("again").EnumerateArray());
        Assert.DoesNotContain("me@example.com", v.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public void One_sign_in_signed_out_is_a_warning_with_sign_in_again_and_the_others_stay_ready()
    {
        if (PoolPageLookTests.EvalPublic($"m.poolAccountLine('running', null, [{{ name: 'second', state: 'signed-out' }}, {{ name: 'account-1', state: 'ready', lastUse: null }}], {NowMs})") is not { } v) return;
        Assert.Equal("warn", v.GetProperty("tone").GetString());
        Assert.Equal("""[{"name":"second","text":"is signed out"}]""", v.GetProperty("out").GetRawText());
        Assert.Equal("""[{"name":"account-1","lastUse":"never used"}]""", v.GetProperty("ready").GetRawText());
        Assert.Equal("""["second"]""", v.GetProperty("again").GetRawText());
    }

    [Fact]
    public void One_sign_in_with_an_ended_plan_is_named_on_the_sign_in_line_without_sign_in_again()
    {
        if (PoolPageLookTests.EvalPublic($"m.poolAccountLine('running', null, [{{ name: 'second', state: 'plan-ended', until: '2026-12-23T10:30:00Z' }}, {{ name: 'account-1', state: 'ready' }}], {NowMs})") is not { } v) return;
        Assert.Equal("""[{"name":"second","text":"has a plan that ended or a payment that is due"}]""", v.GetProperty("out").GetRawText());
        Assert.Empty(v.GetProperty("again").EnumerateArray());
    }

    [Theory]
    [InlineData("true", "tried again by itself at ")]
    [InlineData("false", "pay or renew it, then resume")]
    public void An_ended_plan_pause_says_why_and_never_signed_out(string scheduled, string end)
    {
        if (Line($"{{ status: 'Running', busy: false, pause: {{ reason: 'The plan ended.', accountProblem: true, isPlanEnded: true, retryAt: '2099-01-01T10:00:00Z', restartScheduled: {scheduled} }} }}") is not { } v) return;
        var text = v.GetProperty("text").GetString()!;
        Assert.Equal("plan-ended", v.GetProperty("state").GetString());
        Assert.Contains("plan of the Claude sign-in ended or a payment is due", text, StringComparison.Ordinal);
        Assert.Contains(end, text, StringComparison.Ordinal);
        Assert.StartsWith("Resume now (", Step(v), StringComparison.Ordinal);
    }

    [Fact]
    public void One_sign_in_at_its_limit_is_a_warning_with_the_reset_time_and_no_button()
    {
        if (PoolPageLookTests.EvalPublic($"m.poolAccountLine('running', null, [{{ name: 'second', state: 'limit', until: '2026-12-23T12:30:00Z' }}, {{ name: 'account-1', state: 'ready', lastUse: '2026-12-23T09:59:30Z' }}], {NowMs})") is not { } v) return;
        Assert.Equal("warn", v.GetProperty("tone").GetString());
        var text = v.GetProperty("out")[0].GetProperty("text").GetString()!;
        Assert.Matches(@"^is at its usage limit until \d\d:\d\d$", text);
        Assert.Empty(v.GetProperty("again").EnumerateArray());
        Assert.Equal(1, v.GetProperty("ready").GetArrayLength());
    }

    [Fact]
    public void The_sign_in_lines_show_session_and_week_usage_with_reset_times_and_why_one_gets_no_new_runs_and_nothing_for_a_missing_reading()
    {
        const string rows = "[{ name: 'one', state: 'ready', usage: { sessionPercent: 19, sessionResetsAt: '2026-12-23T11:20:00Z', weekPercent: 96, weekResetsAt: '2026-12-28T20:00:00Z', blocked: 'week', limitPercent: 95 } },"
            + " { name: 'two', state: 'ready' }]";
        if (PoolPageLookTests.EvalPublic($"m.signInLines('running', null, {rows}, {NowMs})") is not { } v) return;

        var one = v[0];
        Assert.Matches(@"^5 h 19 % \(resets \d\d:\d\d\) · week 96 % \(resets Dec 28 \d\d:\d\d\)$", one.GetProperty("usage").GetString());
        Assert.Matches(@"^no new runs: week at 96 % \(limit 95 %\), until Dec 28 \d\d:\d\d$", one.GetProperty("why").GetString());
        Assert.False(v[1].TryGetProperty("usage", out _) || v[1].TryGetProperty("why", out _));
    }

    [Theory]
    [InlineData("usage-limit", "[\"account-1\"]")]
    [InlineData("signed-out", "[]")]
    public void When_every_sign_in_is_unusable_only_a_usage_limit_pause_offers_sign_in_again(string lineState, string again)
    {
        if (PoolPageLookTests.EvalPublic($"m.poolAccountLine('{lineState}', null, [{{ name: 'second', state: 'limit' }}, {{ name: 'account-1', state: 'signed-out' }}], {NowMs})") is not { } v) return;
        Assert.Equal("warn", v.GetProperty("tone").GetString());
        Assert.Equal(2, v.GetProperty("out").GetArrayLength());
        Assert.Equal(again, v.GetProperty("again").GetRawText());
        Assert.DoesNotContain("Nothing running is touched", v.GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[{ name: 'second', state: 'ready' }, { name: 'account-1', state: 'ready' }]")]
    [InlineData("[{ name: 'default', isDefault: true, state: 'ready' }]")]
    public void A_usage_limit_pause_with_every_sign_in_ready_is_not_a_warning(string rows)
    {
        if (PoolPageLookTests.EvalPublic($"m.poolAccountLine('usage-limit', null, {rows}, {NowMs})") is not { } v) return;
        Assert.Equal("quiet", v.GetProperty("tone").GetString());
        Assert.Empty(v.GetProperty("out").EnumerateArray());
    }

    [Fact]
    public void A_single_default_sign_in_that_failed_the_account_check_is_a_warning_with_sign_in_again()
    {
        if (PoolPageLookTests.EvalPublic($"m.poolAccountLine('idle', {{ loggedIn: false }}, [{{ name: 'default', isDefault: true, state: 'ready' }}], {NowMs})") is not { } v) return;
        Assert.Equal("warn", v.GetProperty("tone").GetString());
        Assert.Equal("""[{"name":"default","text":"is signed out"}]""", v.GetProperty("out").GetRawText());
        Assert.Equal("""["default"]""", v.GetProperty("again").GetRawText());
    }

    [Fact]
    public void A_sign_in_failure_of_the_agent_shows_the_signed_out_line_while_nothing_runs()
    {
        if (PoolPageLookTests.EvalPublic("m.poolStateLine({ status: 'Failed', busy: false }, { queued: 2, signInFailure: true }).state") is not { } v) return;
        Assert.Equal("signed-out", v.GetString());
    }
}
