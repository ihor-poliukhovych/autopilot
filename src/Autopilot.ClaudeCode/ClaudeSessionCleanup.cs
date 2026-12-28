namespace Autopilot.ClaudeCode;

/// <summary>
/// Deletes the stored session of one finished run (ADR 0287): <c>&lt;config&gt;/projects/&lt;slug&gt;/&lt;id&gt;.jsonl</c> and the
/// <c>&lt;id&gt;/</c> folder next to it. The id is a new GUID the runner made, so no other session matches; anything that is
/// not a GUID is refused.
/// </summary>
public static class ClaudeSessionCleanup
{
    public static void Delete(string? configFolder, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(configFolder) || !Guid.TryParse(sessionId, out var guid))
        {
            return;
        }

        string id = guid.ToString();
        try
        {
            string projects = Path.Combine(configFolder, "projects");
            if (!Directory.Exists(projects))
            {
                return;
            }

            foreach (string slug in Directory.EnumerateDirectories(projects))
            {
                DeleteQuietly(() => File.Delete(Path.Combine(slug, id + ".jsonl")));
                string folder = Path.Combine(slug, id);
                if (Directory.Exists(folder) && (File.GetAttributes(folder) & FileAttributes.ReparsePoint) == 0)
                {
                    DeleteQuietly(() => Directory.Delete(folder, recursive: true));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // A leftover session is only disk space; the run's result is not affected.
        }
    }

    private static void DeleteQuietly(Action delete)
    {
        try
        {
            delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
