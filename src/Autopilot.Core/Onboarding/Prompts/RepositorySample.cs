using System.Text;

namespace Autopilot.Core.Onboarding.Prompts;

/// <summary>
/// The only place that bounds how much of a repository the onboarding analyst sees.
/// </summary>
public sealed record RepositorySampleLimits(int MaxFiles, int MaxBytesPerFile, int MaxTotalBytes)
{
    public const int DefaultMaxFiles = 40;
    public const int DefaultMaxBytesPerFile = 8 * 1024;
    public const int DefaultMaxTotalBytes = 128 * 1024;

    public static RepositorySampleLimits Default { get; } = new(DefaultMaxFiles, DefaultMaxBytesPerFile, DefaultMaxTotalBytes);
}

/// <summary>
/// One sampled file: path relative to the repository root (forward slashes), its possibly cut text,
/// and the number of bytes read from disk.
/// </summary>
public sealed record SampledFile(string RelativePath, string Content, int Bytes, bool Truncated);

/// <summary>A bounded read of a repository. <see cref="LeftOut"/> counts files not taken because of the limits.</summary>
public sealed record RepositorySample(IReadOnlyList<SampledFile> Files, int LeftOut)
{
    public int TotalBytes => Files.Sum(f => f.Bytes);
}

/// <summary>Reads a bounded, read-only sample of a repository: shallow files first, binary files skipped.</summary>
public static class RepositorySampleReader
{
    private static readonly HashSet<string> SkippedDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", ".vs", ".idea", "dist", "build", "out", "target", ".autopilot",
    };

    public static RepositorySample Read(string root, RepositorySampleLimits? limits = null)
    {
        limits ??= RepositorySampleLimits.Default;
        if (!Directory.Exists(root)) return new RepositorySample([], 0);

        var candidates = new List<string>();
        Walk(root, root, candidates);
        var ordered = candidates
            .OrderBy(r => r.Count(c => c == '/'))
            .ThenBy(r => r, StringComparer.Ordinal)
            .ToList();

        var files = new List<SampledFile>();
        var total = 0;
        var leftOut = 0;
        foreach (var rel in ordered)
        {
            var remaining = Math.Min(limits.MaxBytesPerFile, limits.MaxTotalBytes - total);
            if (files.Count >= limits.MaxFiles || remaining <= 0)
            {
                leftOut++;
                continue;
            }

            var read = ReadText(Path.Combine(root, rel), remaining);
            if (read is null) continue;
            var (text, bytes, truncated) = read.Value;
            files.Add(new SampledFile(rel, text, bytes, truncated));
            total += bytes;
        }

        return new RepositorySample(files, leftOut);
    }

    private static void Walk(string root, string dir, List<string> result)
    {
        List<string> files, dirs;
        try
        {
            files = Directory.EnumerateFiles(dir).ToList();
            dirs = Directory.EnumerateDirectories(dir).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return;
        }

        result.AddRange(files.Select(f => Path.GetRelativePath(root, f).Replace('\\', '/')));
        foreach (var sub in dirs)
        {
            if (SkippedDirs.Contains(Path.GetFileName(sub))) continue;
            if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
            Walk(root, sub, result);
        }
    }

    // Reads at most maxBytes; null for binary or unreadable files.
    private static (string Text, int Bytes, bool Truncated)? ReadText(string path, int maxBytes)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var buffer = new byte[maxBytes];
            var read = 0;
            int n;
            while (read < maxBytes && (n = stream.Read(buffer, read, maxBytes - read)) > 0) read += n;
            if (Array.IndexOf(buffer, (byte)0, 0, read) >= 0) return null;
            var truncated = stream.Length > read;
            var text = Encoding.UTF8.GetString(buffer, 0, read);
            // A cut in the middle of a multi-byte character decodes to U+FFFD; drop it.
            if (truncated) text = text.TrimEnd('�');
            return (text, read, truncated);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
