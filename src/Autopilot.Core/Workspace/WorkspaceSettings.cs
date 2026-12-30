using System.Globalization;

namespace Autopilot.Core.Workspace;

/// <summary>
/// Small named values that belong to the whole workspace, not to one project: the web UI port, the opt-in key
/// setting and the key itself. Stored in the workspace database, never in a repository.
/// </summary>
public sealed class WorkspaceSettings(Workspace workspace)
{
    /// <summary>The workspace these settings belong to, for stores of the same assembly that keep rows next to a setting.</summary>
    internal Workspace Workspace => workspace;

    public const string UiPort = "ui.port";
    public const string UiRequireKey = "ui.requireKey";
    public const string UiKey = "ui.key";

    /// <summary>Autopilot mode for every project: the pool master answers questions meant for a person.</summary>
    public const string AutopilotMode = "pool.autopilotMode";

    /// <summary>Autopilot mode as switched; null when it was never switched in this workspace.</summary>
    public bool? AutopilotModeValue() => Get(AutopilotMode) is { } v ? GetBool(AutopilotMode) : null;

    public void SetAutopilotMode(bool on) => Set(AutopilotMode, on ? "true" : "false");

    /// <summary>Name of the project's webhook secret. It lives here and never in autopilot.json.</summary>
    public static string WebhookSecretName(string projectKey) => "notifications.webhook.secret." + projectKey;

    public string? Get(string name)
    {
        using var connection = workspace.Open();
        using var command = Db.Command(connection, "SELECT value FROM workspace_settings WHERE name = $n", ("$n", name));
        return command.ExecuteScalar() as string;
    }

    public void Set(string name, string value)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "INSERT INTO workspace_settings (name, value) VALUES ($n, $v) ON CONFLICT(name) DO UPDATE SET value = $v", ("$n", name), ("$v", value));
    }

    /// <summary>Sets <paramref name="name"/> only while it still holds <paramref name="old"/> (null: it has no value). False when another process was first.</summary>
    public bool Swap(string name, string? old, string value)
    {
        using var connection = workspace.Open();
        return old is null
            ? Db.Execute(connection, "INSERT OR IGNORE INTO workspace_settings (name, value) VALUES ($n, $v)", ("$n", name), ("$v", value)) == 1
            : Db.Execute(connection, "UPDATE workspace_settings SET value = $v WHERE name = $n AND value = $o", ("$n", name), ("$v", value), ("$o", old)) == 1;
    }

    public bool Remove(string name)
    {
        using var connection = workspace.Open();
        return Db.Execute(connection, "DELETE FROM workspace_settings WHERE name = $n", ("$n", name)) > 0;
    }

    public bool GetBool(string name) =>
        Get(name) is { } v && (v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1" || v.Equals("on", StringComparison.OrdinalIgnoreCase));

    public int? GetInt(string name) =>
        int.TryParse(Get(name), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
}
