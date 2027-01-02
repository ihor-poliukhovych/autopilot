using System.Text;

namespace Autopilot.Core.Git;

/// <summary>
/// One file of a commit read as text lines. <see cref="Kind"/> is "text", "binary" (a NUL byte in its first 8000 bytes),
/// "toobig" (over the byte limit, not read) or "missing". <see cref="Lines"/> is kept only when the caller asked for them.
/// </summary>
public sealed record BlobRead(string Kind, int LineCount, IReadOnlyList<string>? Lines)
{
    public static readonly BlobRead Missing = new("missing", 0, null);

    public static readonly BlobRead TooBig = new("toobig", 0, null);

    /// <summary>Tells text from binary and splits the text into lines (a final newline does not start another line).</summary>
    public static BlobRead Classify(byte[] bytes, bool keepLines)
    {
        if (Array.IndexOf(bytes, (byte)0, 0, Math.Min(bytes.Length, 8000)) >= 0)
        {
            return new BlobRead("binary", 0, null);
        }

        var lines = Encoding.UTF8.GetString(bytes).Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return new BlobRead("text", lines.Count, keepLines ? lines : null);
    }
}
