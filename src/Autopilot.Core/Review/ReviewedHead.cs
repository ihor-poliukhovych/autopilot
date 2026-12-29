namespace Autopilot.Core.Review;

/// <summary>
/// The commit the last review round of a run read, kept in <c>reviewed-head.txt</c> in the run folder. The next round
/// reviews only the change since that commit (the fix diff), so a long review-fix loop does not re-read the whole change.
/// </summary>
public static class ReviewedHead
{
    /// <summary>The file in the run folder.</summary>
    public const string FileName = "reviewed-head.txt";

    /// <summary>The commit of the last review round, or null when there is none or the file cannot be read.</summary>
    public static async Task<string?> ReadAsync(string runFolder, CancellationToken ct = default)
    {
        try
        {
            var path = Path.Combine(runFolder, FileName);
            if (!File.Exists(path))
            {
                return null;
            }

            var text = (await File.ReadAllTextAsync(path, ct).ConfigureAwait(false)).Trim();
            return text.Length == 0 ? null : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Forgets the saved commit, so the next review reads the whole change.</summary>
    public static void Delete(string runFolder)
    {
        try
        {
            File.Delete(Path.Combine(runFolder, FileName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file that stays is overwritten by the next round; a stale commit only narrows the next read, never wrongly approves.
        }
    }

    /// <summary>Saves the commit a review round reads. A file that cannot be written is ignored: the next round then reads the whole change.</summary>
    public static async Task WriteAsync(string runFolder, string commit, CancellationToken ct = default)
    {
        try
        {
            await File.WriteAllTextAsync(Path.Combine(runFolder, FileName), commit, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignored on purpose: the next round then reads the whole change (see the summary above).
        }
    }
}
