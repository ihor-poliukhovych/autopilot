namespace Autopilot.Core.Workspace;

/// <summary>
/// Gives each agent run the next Claude Code sign-in of the workspace in turn (round robin, ADR 0074). The turn is kept in
/// the workspace database, so the processes of the pool share it. No usage percent or token count is looked at. With no
/// sign-in added, every run gets <see cref="ClaudeSignIn.Default"/> and nothing is stored.
/// </summary>
public sealed class ClaudeSignInRotation(Workspace workspace)
{
    private readonly ClaudeSignIns _signIns = new(new WorkspaceSettings(workspace));

    /// <summary>The sign-in the next run takes. Moves the turn on.</summary>
    public ClaudeSignIn Next()
    {
        var list = _signIns.List();
        if (list.Count == 1)
        {
            return list[0];
        }

        using var connection = workspace.Open();
        Db.Execute(connection, "BEGIN IMMEDIATE");
        try
        {
            var last = Db.Query(connection, r => r.GetString(0), "SELECT last_name FROM claude_sign_in_turn WHERE id = 1").FirstOrDefault();
            var at = last is null ? -1 : list.ToList().FindIndex(s => s.Name == last);
            var next = list[(at + 1) % list.Count];
            Db.Execute(connection,
                "INSERT INTO claude_sign_in_turn (id, last_name, updated_at) VALUES (1, $n, $t) ON CONFLICT(id) DO UPDATE SET last_name = $n, updated_at = $t",
                ("$n", next.Name), ("$t", Db.Stamp(DateTimeOffset.UtcNow)));
            Db.Execute(connection, "COMMIT");
            return next;
        }
        catch
        {
            Db.Execute(connection, "ROLLBACK");
            throw;
        }
    }

    /// <summary>The sign-in of that name: "default" is always the default folder; null when the list has none of that name (it was removed).</summary>
    public ClaudeSignIn? Find(string name) =>
        name == ClaudeSignIn.DefaultName ? ClaudeSignIn.Default : _signIns.Configured().FirstOrDefault(s => s.Name == name);
}
