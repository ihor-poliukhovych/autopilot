namespace Autopilot.Web.Tests;

/// <summary>Task 654: one live indicator in the header for every page; the router clears it and only one timer runs at a time.</summary>
public sealed class HeaderLiveTests
{
    [Fact]
    public void The_header_has_one_slot_between_the_pool_chip_and_the_autopilot_switch()
    {
        var html = WwwrootFiles.Read("index.html");
        var chip = html.IndexOf("id=\"status-chip\"", StringComparison.Ordinal);
        var slot = html.IndexOf("id=\"header-live\"", StringComparison.Ordinal);
        var toggle = html.IndexOf("id=\"autopilot-toggle\"", StringComparison.Ordinal);
        Assert.True(chip > 0 && chip < slot && slot < toggle);
        Assert.Contains("clearLive();", WwwrootFiles.Read("js/app.js"));
    }

    [Theory]
    [InlineData("js/inbox.js")]
    [InlineData("js/tasks.js")]
    [InlineData("js/pipeline.js")]
    [InlineData("js/pool.js")]
    public void Each_live_page_mounts_its_indicator_in_the_header_and_not_in_its_toolbar(string file)
    {
        var js = WwwrootFiles.Read(file);
        Assert.Contains("mountLive(live)", js);
        Assert.DoesNotMatch(@"h\([^)]*\blive\)\s*[,)]", js.Replace("liveIndicator(", ""));
        Assert.DoesNotContain("append(live)", js);
        Assert.DoesNotContain(", live, action", js);
    }

    [Fact]
    public void Mounting_replaces_and_stops_the_old_indicator_and_clearing_empties_the_slot()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const intervals = [];
            globalThis.setInterval = (fn, ms) => { const t = { fn, ms, live: true }; intervals.push(t); return t; };
            globalThis.clearInterval = t => { if (t) t.live = false; };
            const slot = { id: 'header-live', hidden: true, children: [],
              replaceChildren(...k) { for (const c of this.children) c.parentNode = null; this.children = k; for (const c of k) c.parentNode = this; } };
            document.getElementById = id => (id === 'header-live' ? slot : null);
            const { liveIndicator, mountLive, clearLive } = await import('./dom.js');
            const a = liveIndicator({ every: 10 }); mountLive(a); a.start();
            const b = liveIndicator({ every: 5 }); mountLive(b); b.start();
            const afterSecond = { inSlot: slot.children.length, running: intervals.filter(t => t.live).length, hidden: slot.hidden };
            clearLive();
            console.log(JSON.stringify({ afterSecond, afterClear: { inSlot: slot.children.length, running: intervals.filter(t => t.live).length, hidden: slot.hidden } }));
            """);
        if (r is not { } v) return;
        var second = v.GetProperty("afterSecond");
        Assert.Equal(1, second.GetProperty("inSlot").GetInt32());
        Assert.Equal(1, second.GetProperty("running").GetInt32());
        Assert.False(second.GetProperty("hidden").GetBoolean());
        var cleared = v.GetProperty("afterClear");
        Assert.Equal(0, cleared.GetProperty("inSlot").GetInt32());
        Assert.Equal(0, cleared.GetProperty("running").GetInt32());
        // The slot stays visible while the next page loads, so the header buttons after it do not move.
        Assert.False(cleared.GetProperty("hidden").GetBoolean());
    }

    [Fact]
    public void The_empty_slot_keeps_the_width_of_the_refresh_icon_from_the_first_paint()
    {
        Assert.DoesNotMatch(@"id=""header-live""[^>]*\bhidden\b", WwwrootFiles.Read("index.html"));
        Assert.Matches(@"\.header-live:empty::before\s*\{[^}]*width:\s*22px", WwwrootFiles.Read("app.css"));
    }
}
