namespace Autopilot.Core.Git;

/// <summary>The short form of a commit id, as shown in logs, reports and comments.</summary>
public static class CommitId
{
    /// <summary>The first <paramref name="length"/> characters of the id, or the whole id when it is shorter.</summary>
    public static string Short(string commit, int length) => commit.Length > length ? commit[..length] : commit;
}
