using Autopilot.Core;
using Autopilot.Core.Evals;
using Autopilot.Core.Pool;
using Autopilot.Core.Scheduling;

namespace Autopilot.Web.Tests;

/// <summary>The account pause banner in the site header: GET /api/pauses and js/pausebanner.js (D-063).</summary>
public sealed class PauseBannerTests
{
    private const string Pauses = "/api/pauses";

    [Fact]
    public async Task Nothing_is_listed_without_a_pause_or_with_a_person_pause_or_another_infrastructure_pause()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var state = new PoolStateStore(ui.Workspace, "demo");

        var (_, none) = await ui.GetAsync(Pauses);
        state.PauseByPerson(DateTimeOffset.UtcNow);
        var (_, person) = await ui.GetAsync(Pauses);
        state.Resume();
        state.Pause("Git could not be started.", DateTimeOffset.UtcNow.AddMinutes(30), DateTimeOffset.UtcNow);
        var (_, git) = await ui.GetAsync(Pauses);

        Assert.Empty(none.EnumerateArray());
        Assert.Empty(person.EnumerateArray());
        Assert.Empty(git.EnumerateArray());
    }

    [Fact]
    public async Task A_usage_limit_pause_is_listed_and_promises_a_restart_only_with_a_scheduled_job()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        new PoolStateStore(ui.Workspace, "demo").Pause(UsageLimit.Reason, DateTimeOffset.UtcNow.AddHours(2), DateTimeOffset.UtcNow);

        var (_, before) = await ui.GetAsync(Pauses);
        ui.Scheduler.Jobs[ScheduleService.ResumeJobName("demo")] = null!;
        var (_, after) = await ui.GetAsync(Pauses);

        var entry = Assert.Single(before.EnumerateArray());
        Assert.Equal("demo", entry.GetProperty("key").GetString());
        Assert.False(string.IsNullOrEmpty(entry.GetProperty("name").GetString()));
        Assert.True(entry.GetProperty("pause").GetProperty("isUsageLimit").GetBoolean());
        Assert.False(entry.GetProperty("pause").GetProperty("restartScheduled").GetBoolean());
        Assert.True(after[0].GetProperty("pause").GetProperty("restartScheduled").GetBoolean());
    }

    [Fact]
    public async Task The_inbox_title_names_the_reset_time_and_says_it_starts_by_itself_only_when_that_is_scheduled()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var retryAt = DateTimeOffset.UtcNow.AddHours(2);
        new PoolStateStore(ui.Workspace, "demo").Pause(UsageLimit.Reason, retryAt, DateTimeOffset.UtcNow);
        var stored = new PoolStateStore(ui.Workspace, "demo").CurrentPause()!;

        var (_, before) = await ui.GetAsync("/api/projects/demo/inbox");
        ui.Scheduler.Jobs[ScheduleService.ResumeJobName("demo")] = null!;
        var (_, after) = await ui.GetAsync("/api/projects/demo/inbox");

        var until = $"The Claude Code account is out of usage until {PoolPause.ResetTime(stored.RetryAt!.Value, TimeZoneInfo.Local)}.";
        Assert.Equal(until + " The pool is paused.", Assert.Single(before.EnumerateArray()).GetProperty("title").GetString());
        Assert.Equal(until + " The pool is paused and starts again by itself.", Assert.Single(after.EnumerateArray()).GetProperty("title").GetString());
    }

    [Fact]
    public void The_paused_title_of_any_other_pause_is_unchanged()
    {
        var now = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

        Assert.Equal("The pool is paused", TaskOperations.PausedTitle(new PoolPause("Git could not be started.", now.AddHours(1), now), TimeZoneInfo.Utc));
        Assert.Equal("The Claude Code account is out of usage until 19:00. The pool is paused.",
            TaskOperations.PausedTitle(new PoolPause(UsageLimit.Reason, now.AddHours(7), now), TimeZoneInfo.Utc));
    }

    // A pause list, an account and the timers as a script; the countdown is driven by a clock the test moves.
    private const string Api = """
        export const calls = [];
        export const state = { pauses: [], email: 'first@example.com' };
        export const get = async url => {
          calls.push('GET ' + url);
          if (url === '/pauses') return state.pauses;
          if (url === '/claude/account') return { loggedIn: false, email: state.email };
          return {};
        };
        export const post = async url => {
          calls.push('POST ' + url);
          if (url.endsWith('/pool/resume')) { state.pauses = []; return { resumed: true, started: true, message: 'Pause lifted and pool run started. Follow it on the Pipeline page.' }; }
          if (url === '/claude/login') return { started: true, url: 'https://claude.example/login', command: 'claude auth login' };
          if (url === '/claude/sign-ins') return { signIn: { name: 'account-1' }, login: { started: true, url: 'https://claude.example/login', command: 'claude auth login' } };
          return {};
        };
        export const put = async () => ({});
        """;

    private const string Setup = """
        const api = await import('./api.js');
        const { pauseBanner } = await import('./pausebanner.js');
        const flush = () => new Promise(r => setTimeout(r, 0));
        let clock = new Date(2026, 10, 29, 16, 22, 0);
        const reset = new Date(2026, 10, 29, 19, 0, 0);
        const limit = (more = {}) => ({ key: 'demo', name: 'Demo', pause: { reason: 'usage', retryAt: reset.toISOString(), createdAt: clock.toISOString(), isUsageLimit: true, accountProblem: true, restartScheduled: false, ...more } });
        const host = document.createElement('div');
        const banner = pauseBanner({ host, api, now: () => clock });
        const part = name => find(host, e => e.attrs['data-part'] === name).map(text).join('|');
        const button = label => find(host, e => e.tag === 'button' && text(e) === label)[0];
        const click = async label => { button(label).listeners.click({ preventDefault() {} }); await flush(); await flush(); };

        """;

    [Fact]
    public void The_banner_shows_the_account_the_reset_time_and_a_live_countdown_and_hides_without_a_pause()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            await banner.setPage('demo'); await flush();
            const none = { hidden: host.hidden, text: text(host) };
            api.state.pauses = [limit()];
            await banner.refresh(); await flush();
            const first = { hidden: host.hidden, account: part('pause-account'), reset: part('pause-reset'), countdown: part('pause-countdown'), when: part('pause-when'), project: part('pause-project') };
            clock = new Date(2026, 10, 29, 18, 59, 30); banner.tick();
            const later = part('pause-countdown');
            await banner.refresh(); await flush();
            clock = new Date(2026, 10, 29, 19, 0, 1); banner.tick();
            const over = part('pause-when');
            clock = new Date(2026, 10, 29, 16, 22, 0);
            api.state.pauses = [limit({ restartScheduled: true })];
            await banner.refresh(); await flush();
            const scheduled = part('pause-when');
            await banner.setPage(null);
            const elsewhere = part('pause-project');
            await banner.setPage('other');
            const otherProject = host.hidden;
            const accountReads = api.calls.filter(c => c === 'GET /claude/account').length;
            console.log(JSON.stringify({ none, first, later, over, scheduled, elsewhere, otherProject, accountReads }));
            """, Api);
        if (r is not { } v) return;
        Assert.True(v.GetProperty("none").GetProperty("hidden").GetBoolean());
        Assert.Equal("", v.GetProperty("none").GetProperty("text").GetString());
        var first = v.GetProperty("first");
        Assert.False(first.GetProperty("hidden").GetBoolean());
        Assert.Equal("Account first@example.com. ", first.GetProperty("account").GetString());
        Assert.Equal("19:00", first.GetProperty("reset").GetString());
        Assert.Equal("2:38:00", first.GetProperty("countdown").GetString());
        Assert.Equal("Resets at 19:00, in 2:38:00. No pool start is scheduled: start it with Run pool.", first.GetProperty("when").GetString());
        Assert.Equal("", first.GetProperty("project").GetString());
        Assert.Equal("0:30", v.GetProperty("later").GetString());
        Assert.StartsWith("The limit reset at 19:00.", v.GetProperty("over").GetString(), StringComparison.Ordinal);
        Assert.EndsWith("A pool start is scheduled for then.", v.GetProperty("scheduled").GetString(), StringComparison.Ordinal);
        Assert.Equal("Demo. ", v.GetProperty("elsewhere").GetString());
        Assert.True(v.GetProperty("otherProject").GetBoolean());
        // Reading the account makes a real Claude Code call: once for one pause, however often the banner refreshes.
        Assert.Equal(1, v.GetProperty("accountReads").GetInt32());
    }

    [Fact]
    public void Resume_now_lifts_the_pause_and_claims_no_run_and_add_a_sign_in_opens_the_login_of_a_new_folder()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            api.state.pauses = [limit()];
            await banner.setPage('demo'); await flush();
            await click('Add a sign-in');
            await banner.refresh(); await flush();
            const links = find(host, e => e.tag === 'a' && e.attrs.href === 'https://claude.example/login').length;
            api.state.email = 'second@example.com';
            await click('Check again');
            const account = part('pause-account');
            await click('Resume now');
            const toast = text(document.getElementById('toasts'));
            console.log(JSON.stringify({ calls: api.calls, links, account, hidden: host.hidden, toast }));
            """, Api);
        if (r is not { } v) return;
        var calls = v.GetProperty("calls").EnumerateArray().Select(c => c.GetString()!).ToList();
        Assert.Contains("POST /claude/sign-ins", calls);
        Assert.DoesNotContain("POST /claude/login", calls); // adding never replaces the login of the current folder
        Assert.Contains("POST /projects/demo/pool/resume", calls);
        Assert.DoesNotContain(calls, c => c.Contains("/pool/run", StringComparison.Ordinal));
        Assert.Equal(1, v.GetProperty("links").GetInt32());
        Assert.Equal("Account second@example.com. ", v.GetProperty("account").GetString());
        Assert.True(v.GetProperty("hidden").GetBoolean());
        Assert.Contains("Pause lifted and pool run started.", v.GetProperty("toast").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_sign_in_pause_has_no_countdown_and_says_it_waits()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            api.state.pauses = [limit({ reason: 'Claude Code is not signed in.', isUsageLimit: false })];
            await banner.setPage('demo'); await flush();
            console.log(JSON.stringify({ text: text(host), countdown: part('pause-countdown'), when: part('pause-when'),
              buttons: find(host, e => e.tag === 'button').map(text) }));
            """, Api);
        if (r is not { } v) return;
        Assert.Equal("", v.GetProperty("countdown").GetString());
        Assert.Equal("Claude Code is not signed in. It does not go on by itself.", v.GetProperty("when").GetString());
        Assert.DoesNotContain("usage limit", v.GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Equal(["Resume now", "Add a sign-in"], v.GetProperty("buttons").EnumerateArray().Select(x => x.GetString()!));
    }

    [Fact]
    public void The_header_has_the_place_for_the_banner_and_the_page_keeps_it_up_to_date()
    {
        Assert.Contains("<div id=\"pause-host\" class=\"pause-host\" hidden></div>", WwwrootFiles.Read("index.html"));
        var app = WwwrootFiles.Read("js/app.js");
        Assert.Contains("headerPause.start();", app);
        Assert.Contains("headerPause.setPage(r.name === 'project' ? r.key : null, { hidden: r.name === 'project' && projectPage(r.tab) === 'pool' });", app);
    }

    [Fact]
    public void The_Pool_page_hides_the_banner_and_the_other_pages_still_show_it()
    {
        // #858: the Pool page says the pause in its own state line with the one Resume and the one Sign in.
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            api.state.pauses = [limit()];
            await banner.setPage('demo', { hidden: true }); await flush();
            const onPool = { hidden: host.hidden, text: text(host) };
            await banner.refresh(); await flush();
            const afterRefresh = host.hidden;
            await banner.setPage('demo'); await flush();
            const onInbox = host.hidden;
            console.log(JSON.stringify({ onPool, afterRefresh, onInbox }));
            """, Api);
        if (r is not { } v) return;
        Assert.True(v.GetProperty("onPool").GetProperty("hidden").GetBoolean());
        Assert.Equal("", v.GetProperty("onPool").GetProperty("text").GetString());
        Assert.True(v.GetProperty("afterRefresh").GetBoolean());
        Assert.False(v.GetProperty("onInbox").GetBoolean());
    }
}
