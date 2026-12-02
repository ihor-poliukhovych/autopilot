using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>The stored goal check of a task (D-070): where it lives and how its caps are kept in range.</summary>
public sealed class GoalCheckStoreTests
{
    private static GoalCheckStore NewStore(string key = "demo") =>
        new(new Autopilot.Core.Workspace.Workspace(Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12])), key);

    [Fact]
    public void A_task_has_no_goal_check_until_a_person_sets_one()
    {
        var store = NewStore();

        Assert.Null(store.Get(7));
        Assert.Null(store.Get("7"));
        Assert.Null(store.Get("not-a-number"));
    }

    [Fact]
    public void Set_stores_the_command_the_caps_and_who_set_it_and_a_second_set_replaces_it()
    {
        var store = NewStore();
        var at = new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);

        store.Set(7, " dotnet test ", 2, 15, 1.5m, "ihor", at);
        store.Set(7, "dotnet build", null, null, null, "ihor", at.AddMinutes(1));

        var check = store.Get("7")!;
        Assert.Equal("dotnet build", check.Command);
        Assert.Equal(GoalCheckLimits.DefaultRounds, check.MaxRounds);
        Assert.Equal(GoalCheckLimits.DefaultMinutes, check.MaxMinutes);
        Assert.Equal(GoalCheckLimits.DefaultSpendUsd, check.MaxSpendUsd);
        Assert.Equal("ihor", check.SetBy);
        Assert.Equal(at.AddMinutes(1), check.SetAt);
    }

    [Fact]
    public void The_caps_are_put_in_range_and_a_value_above_the_ceiling_is_the_ceiling()
    {
        var store = NewStore();

        var check = store.Set(1, "dotnet test", 99, 9999, 500m, "ihor", DateTimeOffset.UnixEpoch);

        Assert.Equal(GoalCheckLimits.CeilingRounds, check.MaxRounds);
        Assert.Equal(GoalCheckLimits.CeilingMinutes, check.MaxMinutes);
        Assert.Equal(GoalCheckLimits.CeilingSpendUsd, check.MaxSpendUsd);
        Assert.Equal(GoalCheckLimits.DefaultRounds, GoalCheckLimits.Rounds(0));
        Assert.Equal(GoalCheckLimits.DefaultSpendUsd, GoalCheckLimits.SpendUsd(-1m));
    }

    [Fact]
    public void Clear_removes_only_that_task_and_says_whether_there_was_one()
    {
        var store = NewStore();
        store.Set(1, "dotnet test", null, null, null, "ihor", DateTimeOffset.UnixEpoch);
        store.Set(2, "dotnet build", null, null, null, "ihor", DateTimeOffset.UnixEpoch);

        Assert.True(store.Clear(1));
        Assert.False(store.Clear(1));

        Assert.Null(store.Get(1));
        Assert.NotNull(store.Get(2));
    }
}
