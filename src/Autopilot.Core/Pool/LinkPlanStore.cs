using System.Text.Json;
using System.Text.RegularExpressions;
using Autopilot.Core.Config;

namespace Autopilot.Core.Pool;

/// <summary>What a link-planner run left for the page: still running, done with a plan, or failed.</summary>
public sealed record LinkPlanResult(string State, IReadOnlyList<ProposedLink> Links, IReadOnlyList<RefusedLink> Refused, string? Error)
{
    public const string Running = "running";
    public const string Done = "done";
    public const string Failed = "failed";
}

/// <summary>
/// The result of a link-planner run, one small file per run in the project's workspace folder. The web page starts the
/// planner as a separate process and reads the file until it is done. Nothing in it changes a task.
/// </summary>
public sealed partial class LinkPlanStore(Workspace.Workspace workspace, string projectKey)
{
    private string Folder => Path.Combine(workspace.ProjectFolder(projectKey), "link-plans");

    /// <summary>True for a token this store made: letters and digits only, so it cannot name another path.</summary>
    public static bool IsToken(string? token) => token is { Length: > 0 and <= 64 } && TokenShape().IsMatch(token);

    public static string NewToken() => Guid.NewGuid().ToString("N");

    private string PathOf(string token) => IsToken(token) ? Path.Combine(Folder, token + ".json") : throw new ArgumentException("Not a link plan token.");

    public void Begin(string token) => Write(token, new LinkPlanResult(LinkPlanResult.Running, [], [], null));

    public void Complete(string token, LinkPlan plan) =>
        Write(token, plan.Error is null ? new LinkPlanResult(LinkPlanResult.Done, plan.Links, plan.Refused, null) : new LinkPlanResult(LinkPlanResult.Failed, [], [], plan.Error));

    public void Fail(string token, string error) => Write(token, new LinkPlanResult(LinkPlanResult.Failed, [], [], error));

    /// <summary>The result of the run, or null when there is no such run.</summary>
    public LinkPlanResult? Read(string token)
    {
        var path = PathOf(token);
        return File.Exists(path) ? JsonSerializer.Deserialize<LinkPlanResult>(File.ReadAllText(path), ConfigLoader.JsonOptions) : null;
    }

    private void Write(string token, LinkPlanResult result)
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(PathOf(token), JsonSerializer.Serialize(result, ConfigLoader.JsonOptions));
        // Old runs are not kept: the page reads a run within minutes.
        foreach (var old in Directory.EnumerateFiles(Folder, "*.json").Where(f => File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-1)))
        {
            try { File.Delete(old); } catch (IOException) { /* held open by another process; a later write deletes it */ }
        }
    }

    [GeneratedRegex("^[A-Za-z0-9]+$")]
    private static partial Regex TokenShape();
}
