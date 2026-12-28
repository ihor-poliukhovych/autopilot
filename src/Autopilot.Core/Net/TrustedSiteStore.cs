using System.Globalization;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Net;

/// <summary>
/// ADR 0275. The exact hosts a person trusts for a project, kept in the workspace database (table <c>trusted_sites</c>), and the
/// links a person declined for one task. Only the Inbox answer of a person and the Settings page write it; no agent tool does.
/// A host matches by name only: trusting <c>example.com</c> does not trust <c>docs.example.com</c>.
/// </summary>
public sealed class TrustedSiteStore(Workspace.Workspace workspace, string projectKey)
{
    /// <summary>
    /// The host in its stored form (lower case, punycode, no dot at the end), or null when the text is not a plain host name.
    /// </summary>
    public static string? Normalize(string? host)
    {
        var text = (host ?? string.Empty).Trim().TrimEnd('.').ToLowerInvariant();
        if (text.Length == 0)
        {
            return null;
        }

        try
        {
            text = new IdnMapping().GetAscii(text).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return null;
        }

        return text.Length > 0 && Uri.CheckHostName(text) == UriHostNameType.Dns && !text.Contains('_', StringComparison.Ordinal) ? text : null;
    }

    public IReadOnlyList<string> List()
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => r.GetString(0), "SELECT host FROM trusted_sites WHERE project_key = $k ORDER BY host", ("$k", projectKey));
    }

    public bool IsTrusted(string host) =>
        Normalize(host) is { } normal && List().Contains(normal, StringComparer.Ordinal);

    /// <summary>Saves the host as trusted; false when the text is not a host name.</summary>
    public bool Add(string host)
    {
        if (Normalize(host) is not { } normal)
        {
            return false;
        }

        using var connection = workspace.Open();
        Db.Execute(connection, "INSERT OR IGNORE INTO trusted_sites (project_key, host, at) VALUES ($k, $h, $t)",
            ("$k", projectKey), ("$h", normal), ("$t", Db.Stamp(TimeProvider.System.GetUtcNow())));
        return true;
    }

    public void Remove(string host)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "DELETE FROM trusted_sites WHERE project_key = $k AND host = $h", ("$k", projectKey), ("$h", Normalize(host) ?? host));
    }

    /// <summary>A person said no for this task: its triage goes on without the link. The host is not trusted, so another task asks again.</summary>
    public void Decline(string workItemId, string host)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "INSERT OR IGNORE INTO link_declines (project_key, work_item_id, host, at) VALUES ($k, $i, $h, $t)",
            ("$k", projectKey), ("$i", workItemId), ("$h", Normalize(host) ?? host), ("$t", Db.Stamp(TimeProvider.System.GetUtcNow())));
    }

    public bool IsDeclined(string workItemId, string host)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => r.GetString(0),
            "SELECT host FROM link_declines WHERE project_key = $k AND work_item_id = $i AND host = $h",
            ("$k", projectKey), ("$i", workItemId), ("$h", Normalize(host) ?? host)).Count > 0;
    }
}
