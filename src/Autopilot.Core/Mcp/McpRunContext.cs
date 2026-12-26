using System.Text.RegularExpressions;

namespace Autopilot.Core.Mcp;

/// <summary>
/// What a listed project MCP server is told about the run that starts it (ADR 0282): <c>AUTOPILOT_TASK_ID</c>, <c>AUTOPILOT_TASK_TITLE</c>
/// (both left out for a run without a task), <c>AUTOPILOT_STEP</c>, <c>AUTOPILOT_RUN_ID</c> and <c>AUTOPILOT_PROJECT</c>.
/// </summary>
public sealed partial record McpRunContext(string? TaskId, string? TaskTitle, string Step, string RunId, string? Project)
{
    [GeneratedRegex(@"\r\n|\r|\n")]
    private static partial Regex LineBreak();

    /// <summary>The title with each line break (CR, LF or CRLF) as one space; everything else unchanged.</summary>
    public static string CleanTitle(string title) => LineBreak().Replace(title, " ");

    /// <summary>The servers with the run's variables on each one.</summary>
    public IReadOnlyDictionary<string, McpServerSpec> ApplyTo(IReadOnlyDictionary<string, McpServerSpec> servers)
    {
        var vars = Variables();
        return servers.ToDictionary(s => s.Key, s => s.Value with { Context = vars }, StringComparer.Ordinal);
    }

    /// <summary>The variables, literal values; a missing or empty part is left out.</summary>
    public IReadOnlyDictionary<string, string> Variables()
    {
        var vars = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(TaskId))
        {
            vars["AUTOPILOT_TASK_ID"] = TaskId;
        }

        if (TaskTitle is not null && TaskId is not null)
        {
            vars["AUTOPILOT_TASK_TITLE"] = CleanTitle(TaskTitle);
        }

        vars["AUTOPILOT_STEP"] = Step;
        vars["AUTOPILOT_RUN_ID"] = RunId;
        if (!string.IsNullOrEmpty(Project))
        {
            vars["AUTOPILOT_PROJECT"] = Project;
        }

        return vars;
    }
}
