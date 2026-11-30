using System.Text;
using Autopilot.Core.Config;
using Autopilot.Core.Settings;

namespace Autopilot.Core.Knowledge;

/// <summary>What one context file becomes: its knowledge entry path, and whether it is written or already there.</summary>
public sealed record KbContextMigrationStep(string Origin, string EntryPath, bool AlreadyMigrated);

/// <summary>The result of a migration: the steps, whether the setting was removed, and what went wrong.</summary>
public sealed record KbContextMigrationResult(IReadOnlyList<KbContextMigrationStep> Steps, bool SettingRemoved, bool DryRun, IReadOnlyList<string> Problems)
{
    public bool Succeeded => Problems.Count == 0;
}

/// <summary>
/// Moves the <c>context</c> setting into the knowledge base: one <c>kind: context</c>, <c>always: true</c> entry per
/// context file, with the full text and the original path in <c>origin</c>. The setting is removed only after every
/// entry is written; the original files are never deleted. Running it again is safe: files already migrated (an
/// entry has their origin) are skipped, and an existing entry file is never overwritten.
/// </summary>
public static class KbContextMigration
{
    public const string Folder = "context";

    /// <summary>Migrates the context setting of the project at <paramref name="repositoryRoot"/>.</summary>
    /// <param name="writeFile">Writes one entry file (absolute path, text); tests replace it to fail a write.</param>
    public static KbContextMigrationResult Run(string repositoryRoot, string? dataFolder, bool dryRun, Action<string, string>? writeFile = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        writeFile ??= File.WriteAllText;
        var root = Path.GetFullPath(repositoryRoot);
        var settings = new ProjectSettingsService(root, dataFolder);
        var context = settings.Read().Config.Context;
        var problems = new List<string>();
        var steps = new List<KbContextMigrationStep>();
        if (context.Count == 0)
        {
            return new KbContextMigrationResult(steps, false, dryRun, problems);
        }

        // Plan every file first, so nothing is written when a path is wrong.
        var files = new List<string>();
        foreach (var raw in context)
        {
            if (ContextPaths.Problem(raw) is { } problem)
            {
                problems.Add(problem);
                continue;
            }

            var entry = ContextPaths.Normalize(raw);
            var full = Path.GetFullPath(Path.Combine(root, entry));
            if (File.Exists(full))
            {
                files.Add(entry);
            }
            else if (Directory.Exists(full))
            {
                files.AddRange(Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories)
                    .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
                    .Order(StringComparer.Ordinal));
            }
            else
            {
                problems.Add($"context entry \"{raw}\" does not exist in the working tree.");
            }
        }

        var existing = KnowledgeScanner.Scan(root).Entries;
        var plan = new List<(KbContextMigrationStep Step, string Text)>();
        var unique = files.Distinct(StringComparer.Ordinal).ToList();

        // Entry paths this run already uses: entries migrated earlier from these files, and targets planned below.
        // Case is ignored because the file system may be case-insensitive (Windows).
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in unique)
        {
            if (MigratedEntry(existing, file) is { } done)
            {
                taken.Add(done.Path);
            }
        }

        foreach (var file in unique)
        {
            var text = File.ReadAllText(Path.Combine(root, file));
            if (text.Contains('\0', StringComparison.Ordinal))
            {
                problems.Add($"{file} is a binary file; it cannot become a knowledge entry. Remove it from \"context\" first.");
                continue;
            }

            if (MigratedEntry(existing, file) is { } done)
            {
                steps.Add(new KbContextMigrationStep(file, done.Path, AlreadyMigrated: true));
                continue;
            }

            var target = EntryPath(file);
            if (!taken.Contains(target) && File.Exists(Path.Combine(root, target)))
            {
                problems.Add($"{target} already exists and was not migrated from {file}; it is not overwritten. Move it, or set its origin to {file}.");
                continue;
            }

            // Two context files can share a slug (docs/a.b.md and docs/a-b.md, docs/rules and docs/rules.md):
            // the later one gets a -2, -3 ... suffix, skipping any path that is taken or already on disk.
            var stem = target[..^3];
            for (var n = 2; taken.Contains(target) || File.Exists(Path.Combine(root, target)); n++)
            {
                target = $"{stem}-{n}.md";
            }

            taken.Add(target);

            var step = new KbContextMigrationStep(file, target, AlreadyMigrated: false);
            steps.Add(step);
            plan.Add((step, EntryText(file, text)));
        }

        if (problems.Count > 0 || dryRun)
        {
            return new KbContextMigrationResult(steps, false, dryRun, problems);
        }

        foreach (var (step, text) in plan)
        {
            try
            {
                var full = Path.Combine(root, step.EntryPath);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                writeFile(full, text);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problems.Add($"Could not write {step.EntryPath}: {ex.Message}. The \"context\" setting was kept; run the migration again.");
                return new KbContextMigrationResult(steps, false, dryRun, problems);
            }
        }

        settings.RemoveKey("context");
        return new KbContextMigrationResult(steps, true, dryRun, problems);
    }

    private static KbEntry? MigratedEntry(IEnumerable<KbEntry> existing, string file) =>
        existing.FirstOrDefault(e => string.Equals(e.Origin, file, StringComparison.OrdinalIgnoreCase));

    /// <summary>The entry path for a context file: docs/agent-rules.md becomes docs/knowledge/context/docs-agent-rules.md.</summary>
    public static string EntryPath(string origin)
    {
        var name = origin.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? origin[..^3] : origin;
        var slug = new StringBuilder();
        foreach (var c in name)
        {
            slug.Append(char.IsLetterOrDigit(c) || c is '-' or '_' ? char.ToLowerInvariant(c) : '-');
        }

        return $"{KnowledgeScanner.DefaultKbPath}/{Folder}/{slug.ToString().Trim('-')}.md";
    }

    /// <summary>The entry file: front matter (title, kind context, always, origin), then the file's full text unchanged.</summary>
    public static string EntryText(string origin, string text)
    {
        var front = new StringBuilder();
        front.Append("---\n");
        front.Append($"title: {Quote(origin)}\n");
        front.Append("kind: context\n");
        front.Append("always: true\n");
        front.Append($"origin: {Quote(origin)}\n");
        front.Append("---\n");
        return front + text.TrimStart('﻿');
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "'", StringComparison.Ordinal) + "\"";
}
