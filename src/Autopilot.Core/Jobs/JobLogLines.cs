namespace Autopilot.Core.Jobs;

/// <summary>Plain log lines of a job: none of them looks like a "&lt;id&gt;: &lt;step&gt;" progress line, so none becomes the job's step.</summary>
public static class JobLogLines
{
    /// <summary>Which Claude sign-in an agent run used, for example <c>Claude sign-in "work" ran the implementer run of task &lt;id&gt;</c>.</summary>
    public static string SignIn(string id, string role, string signIn) =>
        $"Claude sign-in \"{signIn}\" ran the {role} run of task {id}";
}
