using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Autopilot.Core.Config;
using Autopilot.Core.Git;

namespace Autopilot.Web;

/// <summary>
/// Request body of the decision endpoints. File is the file name (<c>0007-model-per-role.md</c>), never a path.
/// Version is the content hash that the read returned; By is the number of the record that replaces File.
/// </summary>
public sealed record AdrBody(string? File, string? Title, string? Markdown, string? Version, string? By);

/// <summary>
/// The Decisions page: lists, reads, creates, edits, supersedes and deletes architecture decision records, which are
/// plain markdown files named <c>NNNN-title.md</c> in the project's adr.path folder. Only files of that name shape inside
/// that folder are touched (so a path, a traversal, a link or a non-markdown name never gets through). Where the files
/// go is decided by <see cref="KbUpdateFlow"/>: the kb/updates branch and its draft pull request, or, without a remote,
/// uncommitted changes in the working tree (the list then says which files changed, a read-only git status).
/// </summary>
public static partial class DecisionRecords
{
    /// <summary>The sections every record has (the same list as docs/adr/README.md).</summary>
    public static readonly string[] RequiredHeadings = ["Status", "Date", "Context", "Decision", "Consequences"];

    private const int MaxBytes = 200 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false);

    [GeneratedRegex(@"^(\d{4})-[a-z0-9][a-z0-9-]*\.md$")]
    private static partial Regex FileNameShape();

    [GeneratedRegex(@"^#\s+(\d{4})\.\s*(.*?)\s*$")]
    private static partial Regex TitleLine();

    [GeneratedRegex(@"\d{4}")]
    private static partial Regex Number();

    public static async Task<object> ListAsync(ProjectScope scope, CancellationToken ct, bool pullRequest = false)
    {
        var (rel, abs) = Folder(scope, create: false);
        var records = Scan(abs);
        var changed = pullRequest ? null : await ChangedAsync(scope, rel, ct).ConfigureAwait(false);
        return new
        {
            path = rel,
            exists = Directory.Exists(abs),
            hasTemplate = abs is not null && File.Exists(System.IO.Path.Combine(abs, "template.md")),
            items = records.Select(r => new { r.File, r.Number, r.Title, r.Status, r.StatusKind, r.SupersededBy, r.Date }).ToList(),
            changed,
            pullRequest,
            note = pullRequest
                ? "Changes are committed to one branch and collected in one draft pull request. A person merges it. Agent runs read the committed files, so a change acts after the merge."
                : "This project has no remote to open a pull request on. Changes are saved as files and stay uncommitted in the project folder: commit them yourself. Agent runs read the committed files.",
        };
    }

    public static object Read(ProjectScope scope, string? file)
    {
        var (_, abs) = Folder(scope, create: false);
        var name = ValidName(file);
        var path = System.IO.Path.Combine(abs, name);
        if (!File.Exists(path) || IsLink(path)) throw new NotFoundException($"There is no decision record '{name}'.");
        var all = Scan(abs);
        var record = all.First(r => r.File == name);
        var linkedFrom = all.Where(o => o.File != name && Mentions(o, record)).Select(o => new { o.File, o.Title, o.Number }).ToList();
        var linksTo = all.Where(o => o.File != name && Mentions(record, o)).Select(o => new { o.File, o.Title, o.Number }).ToList();
        return new
        {
            record.File, record.Number, record.Title, record.Status, record.StatusKind, record.SupersededBy, record.Date,
            markdown = record.Text, version = Version(path),
            missingHeadings = MissingHeadings(record.Text),
            linkedFrom, linksTo,
        };
    }

    public static object Create(ProjectScope scope, AdrBody b)
    {
        var title = (b.Title ?? string.Empty).Trim();
        if (title.Length == 0) throw new ArgumentException("The title must not be empty.");
        if (title.Length > 120 || title.Any(char.IsControl)) throw new ArgumentException("The title must be one line of at most 120 characters.");
        var (_, abs) = Folder(scope, create: true);
        var next = Scan(abs).Select(r => int.Parse(r.Number, CultureInfo.InvariantCulture)).DefaultIfEmpty(0).Max() + 1;
        var number = next.ToString("0000", CultureInfo.InvariantCulture);
        var name = $"{number}-{Slug(title)}.md";
        var template = System.IO.Path.Combine(abs, "template.md");
        var text = File.Exists(template) && !IsLink(template) ? Normalize(File.ReadAllText(template)) : BuiltInTemplate;
        var lines = text.Split('\n').ToList();
        var first = lines.FindIndex(l => l.TrimStart().StartsWith("# ", StringComparison.Ordinal));
        var heading = $"# {number}. {title}";
        if (first >= 0) lines[first] = heading; else lines.Insert(0, heading);
        text = string.Join('\n', lines);
        text = SetSection(text, "Status", "proposed");
        text = SetSection(text, "Date", DateOnly.FromDateTime(scope.Options.Clock.GetLocalNow().DateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        var path = System.IO.Path.Combine(abs, name);
        try
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            stream.Write(Utf8.GetBytes(text));
        }
        catch (IOException) when (File.Exists(path))
        {
            throw new ConflictException($"There is already a decision record '{name}'.");
        }

        return Read(scope, name);
    }

    public static object Update(ProjectScope scope, AdrBody b)
    {
        var (_, abs) = Folder(scope, create: false);
        var name = ValidName(b.File);
        var path = Existing(abs, name);
        CheckVersion(name, path, b.Version);
        var text = Normalize(b.Markdown ?? string.Empty);
        if (text.Trim().Length == 0) throw new ArgumentException("The text must not be empty.");
        if (Utf8.GetByteCount(text) > MaxBytes) throw new ArgumentException("The text is too long for a decision record.");
        var first = text.Split('\n').FirstOrDefault(l => l.Trim().Length > 0) ?? string.Empty;
        var match = TitleLine().Match(first);
        if (!match.Success || match.Groups[1].Value != name[..4])
            throw new ArgumentException($"The first line must be \"# {name[..4]}. Title\": the number is the file's number.");
        Write(path, text.EndsWith('\n') ? text : text + "\n");
        return Read(scope, name);
    }

    /// <summary>Marks <c>File</c> as superseded by <c>By</c> and accepts <c>By</c> when it was only proposed.</summary>
    public static object Supersede(ProjectScope scope, AdrBody b)
    {
        var (_, abs) = Folder(scope, create: false);
        var oldName = ValidName(b.File);
        var oldPath = Existing(abs, oldName);
        CheckVersion(oldName, oldPath, b.Version);
        var all = Scan(abs);
        var by = (b.By ?? string.Empty).Trim();
        var replacement = (FileNameShape().IsMatch(by) ? all.FirstOrDefault(r => r.File == by) : all.FirstOrDefault(r => r.Number == by))
            ?? throw new NotFoundException($"There is no decision record '{by}' to take its place.");
        var old = all.First(r => r.File == oldName);
        if (replacement.File == oldName) throw new ArgumentException("A decision cannot supersede itself.");
        if (old.StatusKind == "superseded") throw new ConflictException($"{oldName} is already superseded by {old.SupersededBy}.");
        if (replacement.StatusKind == "superseded") throw new ConflictException($"{replacement.File} is itself superseded and cannot take its place.");

        var oldText = Restyle(old.Raw, SetSection(old.Text, "Status", $"superseded by {replacement.Number}"));
        var newPath = System.IO.Path.Combine(abs, replacement.File);
        if (IsLink(newPath)) throw new ArgumentException("The file is a link.");
        var newText = replacement.StatusKind == "proposed" ? Restyle(replacement.Raw, SetSection(replacement.Text, "Status", "accepted")) : null;
        if (newText is not null) Write(newPath, newText);
        Write(oldPath, oldText);
        return new { superseded = Read(scope, oldName), by = Read(scope, replacement.File) };
    }

    public static object Delete(ProjectScope scope, string? file, string? version)
    {
        var (_, abs) = Folder(scope, create: false);
        var name = ValidName(file);
        var path = Existing(abs, name);
        CheckVersion(name, path, version);
        var all = Scan(abs);
        var record = all.First(r => r.File == name);
        var linkedFrom = all.Where(o => o.File != name && Mentions(o, record)).Select(o => o.File).ToList();
        File.Delete(path);
        return new { deleted = true, file = name, linkedFrom };
    }

    // ----- the file name and folder: the only places a path is decided -----

    /// <summary>The file name of a record. Anything but NNNN-lower-case-words.md (a path, "..", another extension) is refused.</summary>
    public static string ValidName(string? file)
    {
        var name = (file ?? string.Empty).Trim();
        if (!FileNameShape().IsMatch(name)) throw new ArgumentException("The file must be a decision record name such as 0007-model-per-role.md.");
        return name;
    }

    private static (string Rel, string Abs) Folder(ProjectScope scope, bool create)
    {
        var configured = AdrConfig.DefaultPath;
        try { configured = ConfigLoader.Load(scope.Project.RepositoryFolder, scope.DataFolder).Adr?.Path ?? configured; }
        catch (ConfigException) { /* a project without a readable config uses the default */ }

        var rel = configured.Replace('\\', '/').Trim().Trim('/');
        var parts = rel.Split('/');
        if (rel.Length == 0 || rel.Contains(':') || parts.Any(p => p is "" or "." or ".."))
            throw new ArgumentException("The setting adr.path must be a folder inside the project.");
        var root = System.IO.Path.GetFullPath(scope.Project.RepositoryFolder).TrimEnd('\\', '/');
        var abs = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, rel));
        if (!abs.StartsWith(root + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The setting adr.path must be a folder inside the project.");
        // Never read or write through a link: no folder between the project and the records may be one.
        for (var cur = abs; cur.Length > root.Length; cur = System.IO.Path.GetDirectoryName(cur) ?? root)
        {
            if (IsLink(cur)) throw new ArgumentException("The ADR folder goes through a link.");
        }

        if (create) Directory.CreateDirectory(abs);
        return (rel, abs);
    }

    private static bool IsLink(string path) =>
        (File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static string Existing(string folder, string name)
    {
        var path = System.IO.Path.Combine(folder, name);
        if (!File.Exists(path)) throw new NotFoundException($"There is no decision record '{name}'.");
        if (IsLink(path)) throw new ArgumentException("The file is a link.");
        return path;
    }

    private static string Version(string path) => KnowledgeWriter.VersionOf(path);

    private static void CheckVersion(string name, string path, string? version)
    {
        if (string.IsNullOrWhiteSpace(version) || !string.Equals(version.Trim(), Version(path), StringComparison.OrdinalIgnoreCase))
            throw new ConflictException($"The record '{name}' changed since it was loaded. Reload it and try again.");
    }

    private static void Write(string path, string text)
    {
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, Utf8.GetBytes(text));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    // ----- reading the records -----

    private sealed record Record(string File, string Number, string Title, string Status, string StatusKind, string? SupersededBy, string? Date, string Raw, string Text);

    private static List<Record> Scan(string folder)
    {
        var list = new List<Record>();
        if (!Directory.Exists(folder)) return list;
        foreach (var path in Directory.GetFiles(folder, "*.md").Order(StringComparer.Ordinal))
        {
            var name = System.IO.Path.GetFileName(path);
            if (!FileNameShape().IsMatch(name) || IsLink(path)) continue;
            string raw;
            try { raw = File.ReadAllText(path); }
            catch (IOException) { continue; }
            list.Add(Parse(name, raw));
        }

        return list;
    }

    private static Record Parse(string name, string raw)
    {
        var text = Normalize(raw);
        var first = text.Split('\n').FirstOrDefault(l => l.Trim().Length > 0) ?? string.Empty;
        var match = TitleLine().Match(first);
        var title = match.Success && match.Groups[2].Value.Length > 0 ? match.Groups[2].Value : name[5..^3].Replace('-', ' ');
        var status = FirstLine(Section(text, "Status"));
        var lower = status.ToLowerInvariant();
        var kind = lower.StartsWith("superseded", StringComparison.Ordinal) ? "superseded"
            : lower.StartsWith("accepted", StringComparison.Ordinal) ? "accepted"
            : lower.StartsWith("proposed", StringComparison.Ordinal) ? "proposed" : "other";
        var by = kind == "superseded" && Number().Match(status) is { Success: true } m ? m.Value : null;
        var date = FirstLine(Section(text, "Date"));
        return new Record(name, name[..4], title, status, kind, by, date.Length == 0 ? null : date, raw, text);
    }

    // A mentions B when its text names B's file or it was superseded by B.
    private static bool Mentions(Record from, Record to) =>
        from.Text.Contains(to.File, StringComparison.OrdinalIgnoreCase) || from.SupersededBy == to.Number;

    public static IReadOnlyList<string> MissingHeadings(string markdown)
    {
        var text = Normalize(markdown);
        var present = text.Split('\n').Where(l => l.StartsWith("## ", StringComparison.Ordinal)).Select(l => l[3..].Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. RequiredHeadings.Where(h => !present.Contains(h))];
    }

    private static string FirstLine(string section) =>
        section.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? string.Empty;

    /// <summary>The text under "## heading" up to the next "## " line, or an empty string.</summary>
    public static string Section(string text, string heading)
    {
        var lines = text.Split('\n');
        var i = Array.FindIndex(lines, l => l.TrimEnd().Equals("## " + heading, StringComparison.OrdinalIgnoreCase));
        if (i < 0) return string.Empty;
        var body = new List<string>();
        for (var j = i + 1; j < lines.Length && !lines[j].StartsWith("## ", StringComparison.Ordinal); j++) body.Add(lines[j]);
        return string.Join('\n', body).Trim();
    }

    /// <summary>Replaces the text under "## heading" with one line. A missing section is added after the title.</summary>
    public static string SetSection(string text, string heading, string value)
    {
        var lines = text.Split('\n').ToList();
        var i = lines.FindIndex(l => l.TrimEnd().Equals("## " + heading, StringComparison.OrdinalIgnoreCase));
        if (i < 0)
        {
            var at = lines.FindIndex(l => l.TrimStart().StartsWith("# ", StringComparison.Ordinal)) + 1;
            lines.InsertRange(at, ["", "## " + heading, "", value]);
            return string.Join('\n', lines);
        }

        var end = i + 1;
        while (end < lines.Count && !lines[end].StartsWith("## ", StringComparison.Ordinal)) end++;
        lines.RemoveRange(i + 1, end - i - 1);
        lines.InsertRange(i + 1, ["", value, ""]);
        return string.Join('\n', lines).TrimEnd('\n') + "\n";
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    // The file keeps the line endings it had.
    private static string Restyle(string original, string text) => original.Contains("\r\n", StringComparison.Ordinal) ? text.Replace("\n", "\r\n") : text;

    private static string Slug(string title)
    {
        var folded = title.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var plain = new string([.. folded.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)]);
        var slug = Regex.Replace(plain, "[^a-z0-9]+", "-").Trim('-');
        if (slug.Length > 60) slug = slug[..60].Trim('-');
        return slug.Length == 0 ? "decision" : slug;
    }

    private const string BuiltInTemplate = """
        # NNNN. Title of the decision

        ## Status

        proposed

        ## Date

        YYYY-MM-DD

        ## Context

        The forces and constraints that make this decision necessary.

        ## Decision

        What we decided, stated plainly.

        ## Consequences

        Good: what gets easier or safer. Bad: what it costs.

        ## Alternatives considered

        Each other option we looked at, and why we did not choose it.
        """;

    // ----- changed files: a read-only "git status" so the page can list what is still to commit -----

    private static async Task<object?> ChangedAsync(ProjectScope scope, string rel, CancellationToken ct)
    {
        var root = scope.Project.RepositoryFolder;
        if (!Directory.Exists(System.IO.Path.Combine(root, ".git")) && !File.Exists(System.IO.Path.Combine(root, ".git"))) return null;
        try
        {
            var result = await GitClient.RunAsync(root, ["status", "--porcelain=v1", "-z", "--untracked-files=all", "--", rel], ct).ConfigureAwait(false);
            return result.Succeeded ? ParseStatus(result.StandardOutput) : null;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>Reads <c>git status --porcelain=v1 -z</c>: one { state, path } per changed file.</summary>
    public static IReadOnlyList<object> ParseStatus(string output)
    {
        var parts = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var list = new List<object>();
        for (var i = 0; i < parts.Length; i++)
        {
            var entry = parts[i];
            if (entry.Length < 4) continue;
            var code = entry[..2];
            var state = code == "??" ? "new" : code.Contains('R') || code.Contains('C') ? "renamed" : code.Contains('D') ? "deleted"
                : code.Contains('A') ? "added" : "modified";
            list.Add(new { state, path = entry[3..] });
            if (code.Contains('R') || code.Contains('C')) i++;
        }

        return list;
    }
}
