using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Jobs;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>Autopilot mode: one switch for the whole workspace, shown in the site header (D-038).</summary>
public sealed class AutopilotModeOperations(WebUiOptions options)
{
    public AutopilotModeView Get()
    {
        var stored = new WorkspaceSettings(options.Workspace).AutopilotModeValue();
        var configs = Projects().Select(TryRead).OfType<Autopilot.Core.Config.AutopilotConfig>().ToList();
        // Until the switch is used, a project that still has the old key true keeps the mode on (its pool reads it).
        var (enabled, source) = stored is { } on
            ? (on, PoolSettingSources.Workspace)
            : configs.Any(c => c.Pool.Master.AnswerHumanQuestions)
                ? (true, PoolSettingSources.Project)
                : (false, PoolSettingSources.Workspace);
        // The list that applies in the current mode, for every project together.
        var stayHuman = configs
            .SelectMany(c => Autopilot.Core.Config.PoolCategories.EffectiveStayHuman(c.Pool.Master, enabled))
            .Distinct(StringComparer.Ordinal).ToList();
        if (configs.Count == 0)
        {
            stayHuman = [.. (enabled ? Autopilot.Core.Config.PoolCategories.AutopilotStayHuman : Autopilot.Core.Config.PoolCategories.DefaultStayHuman)];
        }

        // The list that applies once the mode is on: the switch-on confirmation shows this one.
        var whenOn = configs.Count == 0
            ? [.. Autopilot.Core.Config.PoolCategories.AutopilotStayHuman]
            : configs.SelectMany(c => Autopilot.Core.Config.PoolCategories.EffectiveStayHuman(c.Pool.Master, true))
                .Distinct(StringComparer.Ordinal).ToList();

        return new AutopilotModeView(enabled, source, stayHuman, whenOn);
    }

    /// <summary>
    /// Switches the mode for every project. Turning it off also removes the old per-project key, so a pool that
    /// still reads only that key stops answering too.
    /// </summary>
    public AutopilotModeView Set(AutopilotModeBody body)
    {
        if (body.Enabled is not { } enabled)
        {
            throw new ArgumentException("Say whether Autopilot mode is on (enabled: true or false).");
        }

        new WorkspaceSettings(options.Workspace).SetAutopilotMode(enabled);
        if (!enabled)
        {
            foreach (var project in Projects())
            {
                Autopilot.Core.Settings.AutopilotModeMigration.RemoveKey(new ProjectScope(options, project).Settings.Path);
            }
        }

        return Get();
    }

    private IReadOnlyList<ProjectRecord> Projects() => new ProjectRegistry(options.Workspace).List();

    private Autopilot.Core.Config.AutopilotConfig? TryRead(ProjectRecord project)
    {
        try
        {
            return new ProjectScope(options, project).Settings.Read().Config;
        }
        catch (Autopilot.Core.Config.ConfigException)
        {
            return null;
        }
    }
}
