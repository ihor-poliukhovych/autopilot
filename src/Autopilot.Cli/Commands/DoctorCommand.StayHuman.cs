using Autopilot.Core.Config;

namespace Autopilot.Cli.Commands;

public sealed partial record DoctorOptions
{
    /// <summary>Whether Autopilot mode is switched on in the workspace (null: never set, the old project key counts).</summary>
    public bool? AutopilotMode { get; init; }
}

public static partial class DoctorCommand
{
    /// <summary>The late checks: the home folder (ADR 0129) and the stayHuman list in Autopilot mode (ADR 0214).</summary>
    private static IEnumerable<CheckResult> HomeAndStayHumanChecks(AutopilotConfig? config, DoctorOptions options) =>
        new[] { HomeFolderCheck(config, options.HomeFolder), KnowledgeFolderCheck(config), StayHumanCheck(config, options.AutopilotMode), UsageStopCheck(config) }.OfType<CheckResult>();

    /// <summary>
    /// WARN when <c>pool.budget.stopAtUsagePercent</c> is set to a value other than the default: no usage source is
    /// connected, so the usage stop is not active. Null otherwise (the default is told in the documents).
    /// </summary>
    public static CheckResult? UsageStopCheck(AutopilotConfig? config)
    {
        if (config is null || config.Pool.Budget.StopAtUsagePercent == new PoolBudgetConfig().StopAtUsagePercent)
        {
            return null;
        }

        return new CheckResult(CheckStatus.Warn, "pool.budget.stopAtUsagePercent",
            $"pool.budget.stopAtUsagePercent is {config.Pool.Budget.StopAtUsagePercent}, but the usage stop is not active: Claude Code gives Autopilot no usage percentage, so no usage source is connected and nothing stops the pool at that value",
            "Use pool.budget.maxAgentRuns to cap the pool; at the subscription limit the pool still pauses until the reset.");
    }

    /// <summary>
    /// WARN when the project's <c>kb.folder</c> (ADR 0274) is set but missing or cannot be read, so agents run without it.
    /// Null when it is not set, or readable.
    /// </summary>
    public static CheckResult? KnowledgeFolderCheck(AutopilotConfig? config)
    {
        var loaded = Autopilot.Core.Knowledge.FolderKnowledge.Load(config?.Kb?.Folder);
        return loaded.Warning is null
            ? null
            : new CheckResult(CheckStatus.Warn, "knowledge folder", loaded.Warning,
                "Plug in the drive or change the folder in Settings, Context and skills; runs go on without it until then.");
    }

    /// <summary>
    /// WARN when the workspace home folder exists but cannot be read, so its entries never reach the agents (ADR 0129).
    /// Null when the folder is missing or readable, or the project opted out with <c>"home": false</c>.
    /// </summary>
    public static CheckResult? HomeFolderCheck(AutopilotConfig? config, string? folder = null)
    {
        var loaded = Autopilot.Core.Knowledge.HomeKnowledge.Load(Autopilot.Core.Knowledge.HomeKnowledge.Resolve(config), folder);
        return loaded.Warning is null
            ? null
            : new CheckResult(CheckStatus.Warn, "home folder", loaded.Warning,
                "Make the folder readable (it must be a real folder, not a link), or move it away; agents run without its entries until then.");
    }

    /// <summary>
    /// WARN when Autopilot mode is on and the project's effective <c>pool.master.stayHuman</c> covers more than secrets
    /// and paid, so the master answers less than the mode promises. Null otherwise (ADR 0214).
    /// </summary>
    public static CheckResult? StayHumanCheck(AutopilotConfig? config, bool? workspaceMode)
    {
        if (config is null || (workspaceMode ?? config.Pool.Master.AnswerHumanQuestions) != true)
        {
            return null;
        }

        var effective = PoolCategories.EffectiveStayHuman(config.Pool.Master, autopilotMode: true);
        if (!PoolCategories.CoversMoreThanAutopilotDefault(effective))
        {
            return null;
        }

        var extra = effective.Where(c => !PoolCategories.AutopilotStayHuman.Contains(c, StringComparer.OrdinalIgnoreCase));
        return new CheckResult(CheckStatus.Warn, "stayHuman",
            $"Autopilot mode is on, but pool.master.stayHuman also keeps {string.Join(", ", extra)} with a person; the master answers none of those questions",
            "Remove pool.master.stayHuman from .autopilot/autopilot.json (the default in Autopilot mode is secrets and paid), or list only those two.");
    }
}
