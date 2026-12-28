namespace Autopilot.ClaudeCode;

/// <summary>
/// Deletes one stored session (ADR 0287): <c>&lt;config&gt;/projects/&lt;slug&gt;/&lt;id&gt;.jsonl</c> and the <c>&lt;id&gt;/</c> folder
/// next to it. The id is a GUID Autopilot made, so no other session matches; anything that is not a GUID is refused.
/// </summary>
public static class ClaudeSessionCleanup
{
    private const int Attempts = 3;

    /// <summary>
    /// False when something of the session is still there after <see cref="Attempts"/> tries; then <paramref name="log"/>
    /// gets one line, which holds nothing of the transcript. Never throws for a file problem.
    /// </summary>
    public static bool Delete(string? configFolder, string sessionId, Action<string>? log = null, Action<int>? pause = null)
    {
        if (string.IsNullOrWhiteSpace(configFolder) || !Guid.TryParse(sessionId, out var guid))
        {
            return true;
        }

        string id = guid.ToString();
        for (int attempt = 1; ; attempt++)
        {
            string? failure = TryDelete(configFolder, id);
            if (failure is null)
            {
                return true;
            }

            if (attempt == Attempts)
            {
                log?.Invoke($"Autopilot could not delete the stored session {id} in {configFolder} ({failure}); it stays on disk.");
                return false;
            }

            (pause ?? (n => Thread.Sleep(100 * n)))(attempt);
        }
    }

    // The type of the first problem, or null when nothing of the session is left.
    private static string? TryDelete(string configFolder, string id)
    {
        string? failure = null;
        try
        {
            string projects = Path.Combine(configFolder, "projects");
            if (!Directory.Exists(projects))
            {
                return null;
            }

            foreach (string slug in Directory.EnumerateDirectories(projects))
            {
                Try(() => File.Delete(Path.Combine(slug, id + ".jsonl")));
                string folder = Path.Combine(slug, id);
                if (Directory.Exists(folder) && (File.GetAttributes(folder) & FileAttributes.ReparsePoint) == 0)
                {
                    Try(() => Directory.Delete(folder, recursive: true));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            failure ??= ex.GetType().Name;
        }

        return failure;

        void Try(Action delete)
        {
            try
            {
                delete();
            }
            catch (DirectoryNotFoundException)
            {
                // The slug folder has no such file.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failure ??= ex.GetType().Name;
            }
        }
    }
}
