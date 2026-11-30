using System.Text;
using System.Text.RegularExpressions;

namespace Autopilot.Web;

/// <summary>
/// Serves a log file from the project's <c>out\</c> folder as text, for the "Open log" viewer (task 604).
/// Only relative paths inside <c>out\</c>; never settings.json, mcp.json or a file that looks like a secret;
/// at most <see cref="DefaultKb"/> KB at a time (the end of the file first, earlier parts with <c>before</c>);
/// anything that looks like a token or key is replaced with <see cref="Marker"/>.
/// </summary>
public static partial class LogFiles
{
    public const string Marker = "[redacted]";
    public const int DefaultKb = 64;
    public const int MaxKb = 1024;

    private static readonly string[] BlockedNames = ["settings.json", "mcp.json"];

    private static readonly string[] SecretWords =
        ["secret", "password", "passwd", "credential", "token", "apikey", "api-key", "api_key", "private", "id_rsa", "id_ed25519", "keystore"];

    private static readonly string[] SecretExtensions = [".pem", ".key", ".pfx", ".p12", ".pub", ".jks", ".kdbx", ".crt", ".cer"];

    public sealed record Chunk(string Path, string Name, long Size, long Start, long End, bool HasMore, string Text);

    /// <summary>Reads the chunk that ends at <paramref name="before"/> (default: the end of the file).</summary>
    public static Chunk Read(string outFolder, string? path, int? kb, long? before)
    {
        var file = Resolve(outFolder, path, out var normalized);
        var cap = (long)Math.Clamp(kb ?? DefaultKb, 1, MaxKb) * 1024;
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var size = stream.Length;
        var end = Math.Clamp(before ?? size, 0, size);
        var start = Math.Max(0, end - cap);
        var buffer = new byte[end - start];
        stream.Seek(start, SeekOrigin.Begin);
        stream.ReadExactly(buffer);

        // Do not start in the middle of a UTF-8 character.
        var skip = 0;
        if (start > 0)
        {
            while (skip < buffer.Length && skip < 4 && (buffer[skip] & 0xC0) == 0x80)
            {
                skip++;
            }
        }

        var text = Redact(Encoding.UTF8.GetString(buffer, skip, buffer.Length - skip));
        return new Chunk(normalized, Path.GetFileName(file), size, start + skip, end, start > 0, text);
    }

    /// <summary>Replaces token-like and key-like strings with the marker.</summary>
    public static string Redact(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        text = PrivateKey().Replace(text, Marker);
        text = KnownTokens().Replace(text, Marker);
        text = Bearer().Replace(text, "$1" + Marker);
        text = Assignment().Replace(text, "$1" + Marker);
        return text;
    }

    /// <summary>True when the file name alone says it is a secret, or one of the files that are never served.</summary>
    public static bool IsBlockedName(string name)
    {
        var lower = name.ToLowerInvariant();
        if (BlockedNames.Contains(lower) || lower == ".env" || lower.StartsWith(".env.", StringComparison.Ordinal)
            || lower.EndsWith(".env", StringComparison.Ordinal))
        {
            return true;
        }

        return SecretExtensions.Any(e => lower.EndsWith(e, StringComparison.Ordinal))
            || SecretWords.Any(w => lower.Contains(w, StringComparison.Ordinal));
    }

    private static string Resolve(string outFolder, string? path, out string normalized)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Say which log file to open (path).");
        }

        if (path.Contains('\0') || path.Contains(':') || path[0] is '/' or '\\' || Path.IsPathRooted(path))
        {
            throw new ArgumentException("Only a path inside the project's out folder can be opened, not an absolute path.");
        }

        var segments = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s is "." or ".."))
        {
            throw new ArgumentException("A log path cannot contain '..'.");
        }

        if (segments.Any(IsBlockedName))
        {
            throw new ArgumentException("This file is not served: it may hold settings or secrets.");
        }

        var root = Path.GetFullPath(outFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, string.Join(Path.DirectorySeparatorChar, segments)));
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Only a path inside the project's out folder can be opened.");
        }

        if (!File.Exists(full))
        {
            throw new NotFoundException($"There is no log file \"{string.Join('/', segments)}\".");
        }

        // A link inside out\ must not lead outside it.
        var real = File.ResolveLinkTarget(full, returnFinalTarget: true)?.FullName;
        if (real is not null && !Path.GetFullPath(real).StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Only a path inside the project's out folder can be opened.");
        }

        normalized = string.Join('/', segments);
        return full;
    }

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?(-----END [A-Z ]*PRIVATE KEY-----|$)")]
    private static partial Regex PrivateKey();

    [GeneratedRegex(@"\b(sk-[A-Za-z0-9_\-]{16,}|gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|xox[abprs]-[A-Za-z0-9\-]{10,}|AKIA[0-9A-Z]{16}|AIza[0-9A-Za-z_\-]{30,}|eyJ[A-Za-z0-9_\-]{8,}\.eyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]*)")]
    private static partial Regex KnownTokens();

    [GeneratedRegex(@"(?i)(\bbearer\s+)[A-Za-z0-9._~+/=\-]{12,}")]
    private static partial Regex Bearer();

    [GeneratedRegex(@"(?i)(""?\b[\w.\-]*(?:api[_\-]?key|token|secret|password|passwd|pwd|authorization|access[_\-]?key|private[_\-]?key|pat)\b""?\s*[:=]\s*""?)(?!\[redacted\])[^\s""',;}]{6,}")]
    private static partial Regex Assignment();
}
