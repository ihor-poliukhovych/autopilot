using Autopilot.Core.Config;
using Autopilot.Core.Pool;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Tests;

public sealed class PoolSettingsResolverTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private static PoolConfig Project() => new()
    {
        Unattended = false,
        Concurrency = 2,
        Master = new PoolMasterConfig { Enabled = true },
        Budget = new PoolBudgetConfig { StopAtUsagePercent = 80 },
        Integration = new IntegrationConfig { Enabled = true },
    };

    [Fact]
    public void A_pool_value_wins_and_its_source_is_pool()
    {
        var result = PoolSettingsResolver.Resolve(Project(), new PoolOverride(true, 4, false, 50, false));

        Assert.Equal(new EffectiveSetting<bool>(true, "pool"), result.Unattended);
        Assert.Equal(new EffectiveSetting<int>(4, "pool"), result.Concurrency);
        Assert.Equal(new EffectiveSetting<bool>(false, "pool"), result.MasterEnabled);
        Assert.Equal(new EffectiveSetting<int>(50, "pool"), result.BudgetStopPercent);
        Assert.Equal(new EffectiveSetting<bool>(false, "pool"), result.IntegrationEnabled);
    }

    [Fact]
    public void A_null_override_or_no_override_row_gives_the_project_value_with_source_project()
    {
        foreach (var pool in new PoolOverride?[] { null, new PoolOverride(null, null, null, null, null) })
        {
            var result = PoolSettingsResolver.Resolve(Project(), pool);

            Assert.Equal(new EffectiveSetting<bool>(false, "project"), result.Unattended);
            Assert.Equal(new EffectiveSetting<int>(2, "project"), result.Concurrency);
            Assert.Equal(new EffectiveSetting<bool>(true, "project"), result.MasterEnabled);
            Assert.Equal(new EffectiveSetting<int>(80, "project"), result.BudgetStopPercent);
            Assert.Equal(new EffectiveSetting<bool>(true, "project"), result.IntegrationEnabled);
        }
    }

    [Fact]
    public void A_mixed_override_resolves_each_field_on_its_own()
    {
        var result = PoolSettingsResolver.Resolve(Project(), new PoolOverride(true, null, null, 60, null));

        Assert.Equal(new EffectiveSetting<bool>(true, "pool"), result.Unattended);
        Assert.Equal(new EffectiveSetting<int>(2, "project"), result.Concurrency);
        Assert.Equal(new EffectiveSetting<bool>(true, "project"), result.MasterEnabled);
        Assert.Equal(new EffectiveSetting<int>(60, "pool"), result.BudgetStopPercent);
        Assert.Equal(new EffectiveSetting<bool>(true, "project"), result.IntegrationEnabled);
    }

    [Fact]
    public void The_effective_stay_human_is_secrets_and_paid_in_Autopilot_mode_and_all_six_outside_it_unless_the_project_sets_a_list()
    {
        var unset = ConfigLoader.Parse("""{ "pool": { "master": { "enabled": true } } }""").Pool;
        var own = ConfigLoader.Parse("""{ "pool": { "master": { "stayHuman": ["rules"] } } }""").Pool;

        Assert.False(unset.Master.StayHumanIsSet);
        Assert.True(own.Master.StayHumanIsSet);
        Assert.Equal(["secrets", "paid"], PoolSettingsResolver.Resolve(unset, null, true).StayHuman!.Value);
        Assert.Equal(["secrets", "stored-data", "contracts", "paid", "settings", "rules"], PoolSettingsResolver.Resolve(unset, null, false).StayHuman!.Value);
        Assert.Equal(["rules"], PoolSettingsResolver.Resolve(own, null, true).StayHuman!.Value);
        Assert.Equal(["rules"], PoolSettingsResolver.Resolve(own, null, false).StayHuman!.Value);
        Assert.Equal(["paid"], PoolSettingsResolver.Resolve(unset, new PoolOverride(null, null, null, null, null, ["paid"]), true).StayHuman!.Value);
    }

    [Fact]
    public void A_not_run_note_after_a_usage_limit_is_retried_only_after_the_reset_and_another_failure_after_thirty_minutes()
    {
        var at = new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero);
        var limit = new MasterReviewNote("1", MasterReviewOutcomes.NotRun, Autopilot.Core.Evals.UsageLimit.Reason, at);
        var reset = at.AddHours(3);

        Assert.False(MasterArrival.NotRunMayRetry(limit, at.AddHours(1), reset));
        Assert.False(MasterArrival.NotRunMayRetry(limit, reset.AddSeconds(-1), reset));
        Assert.True(MasterArrival.NotRunMayRetry(limit, reset, reset));
        var down = limit with { Reason = "claude could not start" };
        Assert.False(MasterArrival.NotRunMayRetry(down, at.AddMinutes(29), reset));
        Assert.True(MasterArrival.NotRunMayRetry(down, at.AddMinutes(30), reset));
    }

    [Fact]
    public void The_store_keeps_a_mixed_override_per_project_and_clears_it()
    {
        var workspace = new Workspace.Workspace(Path.Combine(_temp, "ws"));
        var demo = new PoolStateStore(workspace, "demo");
        var other = new PoolStateStore(workspace, "other");

        Assert.Null(demo.Override());

        demo.SetOverride(new PoolOverride(false, 3, null, null, true));
        Assert.Equal(new PoolOverride(false, 3, null, null, true), demo.Override());
        Assert.Null(other.Override());

        demo.SetOverride(new PoolOverride(null, 1, null, 70, null));
        Assert.Equal(new PoolOverride(null, 1, null, 70, null), demo.Override());

        demo.SetOverride(new PoolOverride(null, null, null, null, null));
        Assert.Null(demo.Override());
    }
}
