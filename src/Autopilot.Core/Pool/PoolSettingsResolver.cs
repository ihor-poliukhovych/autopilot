using Autopilot.Core.Config;

namespace Autopilot.Core.Pool;

/// <summary>Pool-level values stored in the workspace. A null field means "not overridden".</summary>
/// <remarks>Autopilot mode is not here: it is one switch for the whole workspace (<see cref="Autopilot.Core.Workspace.WorkspaceSettings.AutopilotMode"/>).</remarks>
public sealed record PoolOverride(
    bool? Unattended, int? Concurrency, bool? MasterEnabled, int? BudgetStopPercent, bool? IntegrationEnabled,
    IReadOnlyList<string>? StayHuman = null)
{
    public bool IsEmpty => Unattended is null && Concurrency is null && MasterEnabled is null && BudgetStopPercent is null && IntegrationEnabled is null
        && StayHuman is null;
}

public static class PoolSettingSources
{
    public const string Pool = "pool";
    public const string Project = "project";
    public const string Workspace = "workspace";
}

/// <summary>A setting's effective value and where it comes from: "pool" or "project".</summary>
public sealed record EffectiveSetting<T>(T Value, string Source);

public sealed record EffectivePoolSettings(
    EffectiveSetting<bool> Unattended,
    EffectiveSetting<int> Concurrency,
    EffectiveSetting<bool> MasterEnabled,
    EffectiveSetting<int> BudgetStopPercent,
    EffectiveSetting<bool> IntegrationEnabled,
    EffectiveSetting<bool>? AnswerHumanQuestions = null,
    EffectiveSetting<IReadOnlyList<string>>? StayHuman = null);

public static class PoolSettingsResolver
{
    /// <summary>
    /// Each setting on its own: the pool value when it is set, else the project's autopilot.json value. Autopilot
    /// mode comes from the workspace switch (<paramref name="workspaceAutopilotMode"/>); only while that was never
    /// switched does the old project key <c>pool.master.answerHumanQuestions</c> count (source "project").
    /// </summary>
    public static EffectivePoolSettings Resolve(PoolConfig project, PoolOverride? pool, bool? workspaceAutopilotMode = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        var answer = workspaceAutopilotMode is { } mode
            ? new EffectiveSetting<bool>(mode, PoolSettingSources.Workspace)
            : new EffectiveSetting<bool>(project.Master.AnswerHumanQuestions, PoolSettingSources.Project);
        return new EffectivePoolSettings(
            Pick(pool?.Unattended, project.Unattended),
            Pick(pool?.Concurrency, project.Concurrency),
            Pick(pool?.MasterEnabled, project.Master.Enabled),
            Pick(pool?.BudgetStopPercent, project.Budget.StopAtUsagePercent),
            Pick(pool?.IntegrationEnabled, project.Integration.Enabled),
            answer,
            pool?.StayHuman is { } stay
                ? new EffectiveSetting<IReadOnlyList<string>>(stay, PoolSettingSources.Pool)
                : new EffectiveSetting<IReadOnlyList<string>>(PoolCategories.EffectiveStayHuman(project.Master, answer.Value), PoolSettingSources.Project));
    }

    private static EffectiveSetting<T> Pick<T>(T? pool, T project) where T : struct =>
        pool is { } value ? new(value, PoolSettingSources.Pool) : new(project, PoolSettingSources.Project);
}
