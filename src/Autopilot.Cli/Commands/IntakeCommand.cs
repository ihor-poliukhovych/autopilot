using System.CommandLine;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Intake;
using Autopilot.Core.Settings;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Cli.Commands;

/// <summary><c>autopilot intake github</c>: open GitHub issues become tasks in the Inbox. Reads GitHub only.</summary>
internal static class IntakeCommand
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static Command Create(ProjectOptions options, CliContext context) => new("intake", "Take in work from outside. Reads only; nothing is written to the source.")
    {
        CreateGithub(options, context),
    };

    private static Command CreateGithub(ProjectOptions options, CliContext context)
    {
        var once = new Option<bool>("--once") { Description = "Check now, whether or not the interval has passed (the only mode today)." };
        var json = new Option<bool>("--json") { Description = "Print JSON." };
        var command = new Command("github", "Turn the open GitHub issues of intake.github.repository (with the configured labels) into tasks in the Inbox. Safe to repeat: an imported issue is never imported twice.") { once, json };
        command.SetAction(async (parse, ct) =>
        {
            var target = options.Resolve(parse);
            var (project, workspace) = target.RequireRegistered();
            var config = new ProjectSettingsService(target.RepoRoot, target.DataFolder).Read().Config.Intake.Github;
            if (!config.Enabled)
            {
                throw new UsageException("The GitHub intake is off for this project. Switch it on in Settings, or set intake.github.enabled and intake.github.repository in autopilot.json.");
            }

            var report = await new GitHubIntakeService(new LocalTaskService(workspace, project.Key), context.IssueReader ?? new DefaultIssueReader()).RunAsync(config, ct).ConfigureAwait(false);
            await context.Out.WriteLineAsync(parse.GetValue(json)
                ? JsonSerializer.Serialize(new { report.CreatedTasks, report.AlreadyImported, report.Skipped, report.Error, report.SkippedNoLabel }, Json)
                : report.Summary).ConfigureAwait(false);
            return report.Succeeded ? ExitCodes.Ok : ExitCodes.Failure;
        });
        return command;
    }
}
