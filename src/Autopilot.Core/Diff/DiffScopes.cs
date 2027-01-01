using System.Text.Json;
using Autopilot.Core.Git;

namespace Autopilot.Core.Diff;

/// <summary>One commit the pipeline made on the task branch, and the step that made it.</summary>
public sealed record ScopedCommit(string Kind, string Commit);

/// <summary>A diff scope a person can pick: its id and the label shown on the System diff tab.</summary>
public sealed record DiffScope(string Id, string Label);

/// <summary>
/// The diff of one scope. <see cref="Scopes"/> lists the scopes this run has, the whole branch first. <see cref="Files"/> is
/// the same text parsed by <see cref="UnifiedDiffParser"/>: the System diff tab draws it the same way for every scope.
/// A diff above the size limit keeps only its complete files there, and <see cref="OmittedFiles"/> says how many were left out.
/// </summary>
public sealed record ScopedDiff(string Scope, IReadOnlyList<DiffScope> Scopes, string Diff, bool Truncated, IReadOnlyList<DiffFileView> Files, int OmittedFiles);

/// <summary>
/// The commits of a run, stored by step, so the System diff tab can show the whole branch or only what one step changed
/// (Red Test, Implement/Fix, Self-review = the commits that fix review findings). The file is small, lives in the run
/// folder next to <c>base.txt</c>, and is read by the web layer; a commit that is no longer on the branch is ignored.
/// </summary>
public static class DiffScopes
{
    public const string FileName = "diff-scopes.json";
    public const string Whole = "whole";
    public const string RedTest = "redtest";
    public const string Implement = "implement";
    public const string SelfReview = "selfreview";

    private static readonly JsonSerializerOptions Json = SharedFormats.WebJson;

    /// <summary>The scopes in display order, with their labels. The whole branch is always offered and comes first.</summary>
    public static readonly IReadOnlyList<DiffScope> All =
    [
        new(Whole, "Whole branch"),
        new(RedTest, "Red Test"),
        new(Implement, "Implement/Fix"),
        new(SelfReview, "Self-review"),
    ];

    /// <summary>Remembers that <paramref name="commit"/> was made by the step <paramref name="kind"/>. A null commit (nothing to commit) is ignored.</summary>
    public static async Task RecordAsync(string runFolder, string kind, string? commit, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(commit))
        {
            return;
        }

        try
        {
            var list = Load(runFolder).Where(e => e.Commit != commit).ToList();
            list.Add(new ScopedCommit(kind, commit));
            await File.WriteAllTextAsync(Path.Combine(runFolder, FileName), JsonSerializer.Serialize(list, Json), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only a view of the history: a run is never stopped because the list could not be written.
        }
    }

    public static IReadOnlyList<ScopedCommit> Load(string runFolder)
    {
        var path = Path.Combine(runFolder, FileName);
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<List<ScopedCommit>>(File.ReadAllText(path), Json) ?? [] : [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// The raw diff of a scope. The whole branch is the base commit against the branch head. A step scope is the diff of each
    /// commit the step made against its parent, in the order they were made. An unknown scope is the whole branch.
    /// </summary>
    public static async Task<ScopedDiff> ReadAsync(GitClient git, string runFolder, string baseCommit, string branch, string? scope, int maxChars, CancellationToken ct = default)
    {
        var head = await git.TryGetCommitAsync(branch, ct).ConfigureAwait(false);
        var present = new List<ScopedCommit>();
        if (head is not null)
        {
            foreach (var entry in Load(runFolder))
            {
                if (await git.IsAncestorAsync(entry.Commit, head, ct).ConfigureAwait(false))
                {
                    present.Add(entry);
                }
            }
        }

        var scopes = All.Where(s => s.Id == Whole || present.Any(e => e.Kind == s.Id)).ToList();
        var chosen = scopes.FirstOrDefault(s => string.Equals(s.Id, scope, StringComparison.Ordinal))?.Id ?? Whole;
        var text = string.Empty;
        if (head is not null)
        {
            if (chosen == Whole)
            {
                text = await git.GetDiffAsync(baseCommit, head, ct).ConfigureAwait(false);
            }
            else
            {
                var parts = new List<string>();
                foreach (var entry in present.Where(e => e.Kind == chosen))
                {
                    parts.Add(await git.GetDiffAsync(entry.Commit + "^", entry.Commit, ct).ConfigureAwait(false));
                }

                text = string.Concat(parts);
            }
        }

        var truncated = text.Length > maxChars;
        var end = truncated ? UnifiedDiffParser.EndOfLastCompleteFile(text, maxChars) : text.Length;
        return new ScopedDiff(chosen, scopes, truncated ? text[..maxChars] : text, truncated, UnifiedDiffParser.Parse(text[..end]), UnifiedDiffParser.CountFiles(text.AsSpan(end)));
    }
}
