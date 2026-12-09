using System.Security.Cryptography;
using System.Text;
using Autopilot.Core.Knowledge;

namespace Autopilot.Web;

/// <summary>Request body of the knowledge write endpoints. Version is the content hash that GET /kb/entry returned.</summary>
public sealed record KnowledgeBody(
    string? Path, string? Title, string? Kind, string[]? Tags, string? Status, string? Updated, string? Reviewed,
    string[]? Sources, bool? Always, string[]? Roles, string? Markdown, string? Version);

/// <summary>
/// Creates, updates and deletes knowledge entries as files in the knowledge folder. Nothing is committed.
/// A change to an existing file needs the version (content hash) the caller loaded, or it is a 409.
/// </summary>
public static class KnowledgeWriter
{
    private static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>The version of a file: a hash of its bytes.</summary>
    public static string VersionOf(string absolutePath) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(absolutePath))).ToLowerInvariant();

    public static object Create(ProjectScope scope, KnowledgeBody b)
    {
        var (rel, abs) = ResolvePath(scope, b.Path);
        var text = Render(rel, b);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(abs)!);
        try
        {
            using var stream = new FileStream(abs, FileMode.CreateNew, FileAccess.Write);
            stream.Write(Utf8.GetBytes(text));
        }
        catch (IOException) when (File.Exists(abs))
        {
            throw new ConflictException($"There is already a knowledge entry '{rel}'.");
        }

        return KnowledgeReader.Entry(scope, rel);
    }

    public static object Update(ProjectScope scope, KnowledgeBody b)
    {
        var (rel, abs) = ResolvePath(scope, b.Path);
        var text = Render(rel, b);
        CheckVersion(rel, abs, b.Version);
        WriteAtomically(abs, text);
        return KnowledgeReader.Entry(scope, rel);
    }

    /// <summary>Writes the text to a temporary file next to <paramref name="abs"/> and moves it over, so a reader never sees half a file.</summary>
    internal static void WriteAtomically(string abs, string text)
    {
        var temp = abs + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, Utf8.GetBytes(text));
            File.Move(temp, abs, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public static object Delete(ProjectScope scope, string? path, string? version)
    {
        var (rel, abs) = ResolvePath(scope, path);
        CheckVersion(rel, abs, version);
        File.Delete(abs);
        return new { deleted = true, path = rel };
    }

    // 404 when the entry is missing, 409 when the version is missing or stale.
    internal static void CheckVersion(string rel, string abs, string? version)
    {
        if (!File.Exists(abs))
        {
            throw new NotFoundException($"There is no knowledge entry '{rel}'.");
        }

        if (string.IsNullOrWhiteSpace(version) || !string.Equals(version.Trim(), VersionOf(abs), StringComparison.OrdinalIgnoreCase))
        {
            throw new ConflictException($"The entry '{rel}' changed since it was loaded. Reload it and try again.");
        }
    }

    private static (string Rel, string Abs) ResolvePath(ProjectScope scope, string? path)
    {
        var raw = (path ?? string.Empty).Trim();
        if (raw.Length == 0) throw new ArgumentException("A path is required.");
        if (raw.Contains('\0')) throw new ArgumentException("The path is not valid.");
        var slashed = raw.Replace('\\', '/');
        if (System.IO.Path.IsPathRooted(raw) || slashed.StartsWith('/') || slashed.Contains(':'))
            throw new ArgumentException("The path must be relative to the project.");
        var parts = slashed.Split('/');
        if (parts.Any(p => p is ".." or "." or ""))
            throw new ArgumentException("The path must not contain '..' or empty parts.");
        if (!slashed.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only .md files can be knowledge entries.");
        var folder = KnowledgeScanner.DefaultKbPath;
        if (!slashed.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"The path must be inside the knowledge folder '{folder}'.");

        var root = System.IO.Path.GetFullPath(scope.Project.RepositoryFolder);
        var abs = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, slashed));
        var prefix = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, folder)).TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar;
        if (!abs.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"The path must be inside the knowledge folder '{folder}'.");

        // Never write through a link: the folders and the file itself must not be reparse points.
        for (var cur = abs; cur.Length > root.Length; cur = System.IO.Path.GetDirectoryName(cur) ?? root)
        {
            if ((File.Exists(cur) || Directory.Exists(cur)) && (File.GetAttributes(cur) & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("The path goes through a link.");
        }

        return (slashed, abs);
    }

    internal static string Render(string rel, KnowledgeBody b)
    {
        var title = (b.Title ?? string.Empty).Trim();
        if (title.Length == 0) throw new ArgumentException("The title must not be empty.");
        var kind = string.IsNullOrWhiteSpace(b.Kind) ? KbKinds.Note : b.Kind.Trim().ToLowerInvariant();
        if (!KbKinds.IsValid(kind)) throw new ArgumentException($"Unknown kind '{kind}'. Allowed: {string.Join(", ", KbKinds.All)}.");

        var sb = new StringBuilder("---\n");
        sb.Append("title: ").Append(Scalar("title", title)).Append('\n');
        sb.Append("kind: ").Append(kind).Append('\n');
        List("tags", b.Tags);
        if (!string.IsNullOrWhiteSpace(b.Status)) sb.Append("status: ").Append(Scalar("status", b.Status.Trim())).Append('\n');
        Date("updated", b.Updated);
        Date("reviewed", b.Reviewed);
        List("sources", b.Sources);
        if (b.Always == true) sb.Append("always: true\n");
        List("roles", b.Roles);
        sb.Append("---\n");
        var body = (b.Markdown ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
        sb.Append(body);
        if (body.Length > 0 && !body.EndsWith('\n')) sb.Append('\n');
        var text = sb.ToString();

        // The file must read back as the same valid entry.
        var parsed = FrontMatter.Parse(rel, text);
        var errors = parsed.Issues.Where(i => i.Severity == KbIssueSeverity.Error).Select(i => i.Message).ToList();
        if (errors.Count > 0) throw new ArgumentException(string.Join(" ", errors));
        if (parsed.Title != title || parsed.Kind != kind || parsed.Tags.Count != (b.Tags?.Count(t => !string.IsNullOrWhiteSpace(t)) ?? 0))
            throw new ArgumentException("The front matter does not read back as sent. Check the title and tags.");
        return text;

        static string Scalar(string name, string value)
        {
            if (value.Any(char.IsControl)) throw new ArgumentException($"The {name} must be a single line.");
            return value;
        }

        void List(string name, string[]? items)
        {
            var clean = (items ?? []).Select(i => (i ?? string.Empty).Trim()).Where(i => i.Length > 0).ToList();
            foreach (var i in clean)
            {
                if (i.Any(char.IsControl) || i.Contains(',') || i.Contains('[') || i.Contains(']'))
                    throw new ArgumentException($"Bad value in {name}: '{i}'.");
            }

            if (clean.Count > 0) sb.Append(name).Append(": [").Append(string.Join(", ", clean)).Append("]\n");
        }

        void Date(string name, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            if (!DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _))
                throw new ArgumentException($"Bad date for {name}: '{value}' (expected yyyy-MM-dd).");
            sb.Append(name).Append(": ").Append(value.Trim()).Append('\n');
        }
    }
}
