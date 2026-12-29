using System.Text;
using Autopilot.Core.Redaction;

namespace Autopilot.Web;

/// <summary>
/// Serves a log file from the project's <c>out\</c> folder as text, for the "Open log" viewer.
/// Only relative paths inside <c>out\</c>; never settings.json, mcp.json or a file that looks like a secret;
/// at most <see cref="DefaultKb"/> KB at a time (the end of the file first, earlier parts with <c>before</c>);
/// anything that looks like a token or key is masked by <see cref="SecretRedactor"/>.
/// </summary>
public static class LogFiles
{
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
        using var stream = Open(file);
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

    public sealed record StepFile(string Path, string Name, long Size);

    public sealed record StepFiles(string Dir, string? DefaultPath, IReadOnlyList<StepFile> Files);

    /// <summary>
    /// Lists the servable files of one step folder (for example <c>runs/7/1-implementer</c>). The default is
    /// claude-stderr.txt when it is not empty, otherwise claude-stdout.json (shown as its result text).
    /// </summary>
    public static StepFiles List(string outFolder, string? dir)
    {
        var folder = ResolveFolder(outFolder, dir, out var normalized);
        var files = new DirectoryInfo(folder).EnumerateFiles()
            .Where(f => !IsBlockedName(f.Name) && f.LinkTarget is null)
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Select(f => new StepFile(normalized + "/" + f.Name, f.Name, f.Length))
            .ToList();
        var stderr = files.FirstOrDefault(f => f.Name.Equals("claude-stderr.txt", StringComparison.OrdinalIgnoreCase));
        var stdout = files.FirstOrDefault(f => f.Name.Equals("claude-stdout.json", StringComparison.OrdinalIgnoreCase));
        var def = stderr is { Size: > 0 } ? stderr : stdout ?? files.FirstOrDefault();
        return new StepFiles(normalized, def?.Path, files);
    }

    /// <summary>Masks tokens, keys, credentials and personal values with <see cref="SecretRedactor"/>.</summary>
    public static string Redact(string text) => SecretRedactor.Redact(text);

    private const long MaxJsonBytes = 8L * 1024 * 1024;

    // claude-stdout.json is shown as the text of its result, not as raw JSON.
    private static Stream Open(string file)
    {
        var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (!Path.GetFileName(file).Equals("claude-stdout.json", StringComparison.OrdinalIgnoreCase) || stream.Length > MaxJsonBytes)
        {
            return stream;
        }

        using (stream)
        {
            var raw = new StreamReader(stream, Encoding.UTF8).ReadToEnd();
            return new MemoryStream(Encoding.UTF8.GetBytes(ResultText(raw) ?? raw), writable: false);
        }
    }

    private static string? ResultText(string json)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                return root.TryGetProperty("result", out var r) && r.ValueKind == System.Text.Json.JsonValueKind.String ? r.GetString() : null;
            }

            if (root.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var item in root.EnumerateArray().Reverse())
                {
                    if (item.ValueKind == System.Text.Json.JsonValueKind.Object
                        && item.TryGetProperty("result", out var r) && r.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        return r.GetString();
                    }
                }
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Output that is not JSON has no result field; the caller falls back to the raw text.
        }

        return null;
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

    private static string ResolveFolder(string outFolder, string? dir, out string normalized)
    {
        var (full, root) = Combine(outFolder, dir, out var segments);
        if (!Directory.Exists(full))
        {
            throw new NotFoundException($"There is no log folder \"{string.Join('/', segments)}\".");
        }

        var real = Directory.ResolveLinkTarget(full, returnFinalTarget: true)?.FullName;
        if (real is not null && !(Path.GetFullPath(real) + Path.DirectorySeparatorChar).StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Only a path inside the project's out folder can be opened.");
        }

        normalized = string.Join('/', segments);
        return full;
    }

    private static (string Full, string Root) Combine(string outFolder, string? path, out string[] segments)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Say which log file to open (path).");
        }

        if (path.Contains('\0') || path.Contains(':') || path[0] is '/' or '\\' || Path.IsPathRooted(path))
        {
            throw new ArgumentException("Only a path inside the project's out folder can be opened, not an absolute path.");
        }

        segments = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        // Windows drops trailing dots and spaces ("settings.json. " is settings.json) and reads 8.3 names ("SETTIN~1.JSO").
        if (segments.Length == 0 || segments.Any(s => s.TrimEnd('.', ' ').Length == 0 || s.Contains('~')))
        {
            throw new ArgumentException("A log path cannot contain '..'.");
        }

        if (segments.Any(IsBlockedName) || segments.Any(s => IsBlockedName(s.TrimEnd('.', ' '))))
        {
            throw new ArgumentException("This file is not served: it may hold settings or secrets.");
        }

        var root = Path.GetFullPath(outFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, string.Join(Path.DirectorySeparatorChar, segments)));
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Only a path inside the project's out folder can be opened.");
        }

        return (full, root);
    }

    private static string Resolve(string outFolder, string? path, out string normalized)
    {
        var (full, root) = Combine(outFolder, path, out var segments);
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

}
