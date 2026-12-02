using System.Globalization;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Tasks;

/// <summary>
/// The goal check of one task (D-071): a command a person stored on the task and the caps that bound the loop. Autopilot
/// runs the command itself after the implementer and the exit code alone says whether the goal is reached.
/// </summary>
public sealed record GoalCheck(string Command, int MaxRounds, int MaxMinutes, decimal MaxSpendUsd, string SetBy, DateTimeOffset SetAt);

/// <summary>The default and the highest allowed caps of a goal check. A task may lower them or raise them up to the ceiling, never past it.</summary>
public static class GoalCheckLimits
{
    public const int DefaultRounds = 3;
    public const int CeilingRounds = 6;
    public const int DefaultMinutes = 30;
    public const int CeilingMinutes = 120;
    public const decimal DefaultSpendUsd = 5m;
    public const decimal CeilingSpendUsd = 20m;

    /// <summary>The cap in range: a missing or non-positive value is the default, a value above the ceiling is the ceiling.</summary>
    public static int Rounds(int? value) => value is > 0 ? Math.Min(value.Value, CeilingRounds) : DefaultRounds;

    public static int Minutes(int? value) => value is > 0 ? Math.Min(value.Value, CeilingMinutes) : DefaultMinutes;

    public static decimal SpendUsd(decimal? value) => value is > 0 ? Math.Min(value.Value, CeilingSpendUsd) : DefaultSpendUsd;
}

/// <summary>Where the pipeline reads the goal check of a task. Null when the task has none.</summary>
public interface IGoalCheckSource
{
    GoalCheck? Get(string taskId);
}

/// <summary>
/// The goal checks of one project (table <c>task_goal_checks</c>). Only a person writes a row, through the CLI or the site:
/// the text of the task is not used, because an agent can edit it. The store creates its table itself instead of a numbered
/// migration, so an older binary that shares the workspace keeps opening it (D-030).
/// </summary>
public sealed class GoalCheckStore(Workspace.Workspace workspace, string projectKey) : IGoalCheckSource
{
    private const string CreateTable = """
        CREATE TABLE IF NOT EXISTS task_goal_checks (
            project_key TEXT NOT NULL,
            task_number INTEGER NOT NULL,
            command     TEXT NOT NULL,
            max_rounds  INTEGER NOT NULL,
            max_minutes INTEGER NOT NULL,
            max_spend   TEXT NOT NULL,
            set_by      TEXT NOT NULL,
            set_at      TEXT NOT NULL,
            PRIMARY KEY (project_key, task_number)
        );
        """;

    public GoalCheck? Get(string taskId) =>
        LocalTaskService.TryParseNumber(taskId, out var number) ? Get(number) : null;

    public GoalCheck? Get(int number)
    {
        using var connection = Open();
        return Db.Query(connection, Read,
            "SELECT command, max_rounds, max_minutes, max_spend, set_by, set_at FROM task_goal_checks WHERE project_key = $k AND task_number = $n",
            ("$k", projectKey), ("$n", number)).FirstOrDefault();
    }

    /// <summary>Stores the check of a task. The caps are put in range (<see cref="GoalCheckLimits"/>). The caller has checked the command.</summary>
    public GoalCheck Set(int number, string command, int? maxRounds, int? maxMinutes, decimal? maxSpendUsd, string setBy, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(setBy);
        var check = new GoalCheck(command.Trim(), GoalCheckLimits.Rounds(maxRounds), GoalCheckLimits.Minutes(maxMinutes), GoalCheckLimits.SpendUsd(maxSpendUsd), setBy.Trim(), at);
        using var connection = Open();
        Db.Execute(connection,
            """
            INSERT INTO task_goal_checks (project_key, task_number, command, max_rounds, max_minutes, max_spend, set_by, set_at)
            VALUES ($k, $n, $c, $r, $m, $s, $by, $at)
            ON CONFLICT (project_key, task_number) DO UPDATE SET
                command = $c, max_rounds = $r, max_minutes = $m, max_spend = $s, set_by = $by, set_at = $at
            """,
            ("$k", projectKey), ("$n", number), ("$c", check.Command), ("$r", check.MaxRounds), ("$m", check.MaxMinutes),
            ("$s", check.MaxSpendUsd.ToString(CultureInfo.InvariantCulture)), ("$by", check.SetBy), ("$at", Db.Stamp(at)));
        return check;
    }

    /// <summary>Removes the check of a task. Returns false when it had none.</summary>
    public bool Clear(int number)
    {
        using var connection = Open();
        return Db.Execute(connection, "DELETE FROM task_goal_checks WHERE project_key = $k AND task_number = $n", ("$k", projectKey), ("$n", number)) > 0;
    }

    private static GoalCheck Read(SqliteDataReader reader) => new(
        reader.GetString(0),
        reader.GetInt32(1),
        reader.GetInt32(2),
        decimal.Parse(reader.GetString(3), CultureInfo.InvariantCulture),
        reader.GetString(4),
        Db.ParseStamp(reader.GetString(5)));

    private SqliteConnection Open()
    {
        var connection = workspace.Open();
        try
        {
            Db.Execute(connection, CreateTable);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
