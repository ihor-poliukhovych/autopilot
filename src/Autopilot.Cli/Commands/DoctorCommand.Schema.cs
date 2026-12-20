using Autopilot.Core.Workspace;

namespace Autopilot.Cli.Commands;

/// <summary>The migration the workspace database is at and the latest this build knows; <see cref="Problem"/> says why the database could not be read.</summary>
public sealed record WorkspaceSchemaInfo(int? Applied, int Latest, string? Problem = null)
{
    public static WorkspaceSchemaInfo Read(Autopilot.Core.Workspace.Workspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var latest = Autopilot.Core.Workspace.Workspace.LatestVersion;
        try
        {
            using var connection = workspace.Open();
            return new WorkspaceSchemaInfo(Autopilot.Core.Workspace.Workspace.AppliedVersion(connection), latest);
        }
        catch (WorkspaceException ex)
        {
            return new WorkspaceSchemaInfo(ex is WorkspaceTooNewException tooNew ? tooNew.DatabaseVersion : null, latest, ex.Message);
        }
    }
}

public static partial class DoctorCommand
{
    /// <summary>The "workspace schema" line: the applied and the latest version, a failure when the database is newer than this build (ADR 0100, ADR 0201).</summary>
    internal static CheckResult SchemaCheck(WorkspaceSchemaInfo schema)
    {
        var versions = $"applied {(schema.Applied?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown")}, latest this build knows {schema.Latest}";
        return schema.Problem is null
            ? new CheckResult(CheckStatus.Ok, "workspace schema", $"version {versions}")
            : new CheckResult(CheckStatus.Fail, "workspace schema", $"{versions}: {schema.Problem}", "Update Autopilot, or restore a backup of the workspace database as the message says.");
    }
}
