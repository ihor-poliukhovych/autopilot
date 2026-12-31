using System.Text.Json;
using System.Text.RegularExpressions;
using Autopilot.Core.Gate;
using Autopilot.Core.Paths;

namespace Autopilot.Core.PullRequests;

/// <summary>
/// The decision on auto-merge for one published pull request (ADR 0235): <see cref="On"/> when the publisher marked it ready and
/// turned on GitHub auto-merge, otherwise false. <see cref="Reason"/> says why in one sentence and never holds a secret value in full.
/// <see cref="JudgedCommit"/> is the commit the decision was made for (ADR 0289); null for a decision stored before it existed.
/// <see cref="SwitchOffFailed"/>: auto-merge should be off and could not be switched off; the reason says why.
/// <see cref="Unconfirmed"/>: <c>gh</c> did not answer the call that turns it on, so whether it is on is not known.
/// <see cref="DecidedAt"/>: when a publish stored the decision; null for a decision stored before (ADR 0306).
/// <see cref="FailedPullRequests"/>: the numbers (comma separated) of the pull requests whose switch-off failed; null when no
/// switch-off failed or the record is older. <see cref="PullRequest"/>: the number of the pull request the decision was made for;
/// null for a record stored before it existed, which is then bound to the commit alone. <see cref="PublishStartedAt"/>: when a
/// publish of the task started that has not stored its decision (ADR 0311); null when none did or the record is older.
/// </summary>
public sealed record AutoMergeDecision(bool On, string Reason, string? JudgedCommit = null, bool SwitchOffFailed = false,
    bool Unconfirmed = false, DateTimeOffset? DecidedAt = null, string? FailedPullRequests = null, string? PullRequest = null, DateTimeOffset? PublishStartedAt = null)
{
    /// <summary>The number at the end of a pull request address (<c>.../pull/7</c> gives <c>7</c>); null when there is none.</summary>
    public static string? NumberOf(string? url)
    {
        var last = url?.Trim().TrimEnd('/').Split('/').LastOrDefault();
        return last is { Length: > 0 } && last.All(char.IsAsciiDigit) ? last : null;
    }
}

/// <summary>What the publisher needs to decide on auto-merge. The setting is off when <see cref="Enabled"/> is false.</summary>
public sealed record AutoMergeOptions(
    bool Enabled,
    IReadOnlyList<string> RiskPaths,
    IReadOnlyList<string> LeakPatterns,
    Func<string, bool>? HasPendingAssertionChanges = null)
{
    public static AutoMergeOptions Off { get; } = new(false, [], []);
}

/// <summary>The rules that decide whether a pull request may be merged without a person (ADR 0235). Plain code, no model.</summary>
public static class AutoMergeRules
{
    /// <summary>The paths of the gate's own change list: every changed file, and the old name of a renamed one.</summary>
    public static IReadOnlyList<string> PathsOf(IReadOnlyList<FileChange> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        return [.. changes.SelectMany(c => new[] { c.Path, c.OldPath }).OfType<string>().Select(GlobMatcher.Normalize).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// The gate warnings that leave a published change to a person: <c>paths.needs-person</c> (ADR 0258), <c>security.answered-hold</c>
    /// (ADR 0307) and <c>evidence.tests-not-run</c> (ADR 0336). None of them is ever auto-merged. Null when the decision has none.
    /// </summary>
    public static GateFinding? PersonHold(GateDecision? decision) =>
        decision?.Warnings.FirstOrDefault(w => w.RuleId is Pipeline.NeedsPersonHold.Rule or AnsweredSecurityRule or MergeGate.TestsNotRunRule);

    /// <summary>The warning rule of a security task a person answered or commented on (ADR 0307): a person reviews its pull request.</summary>
    public const string AnsweredSecurityRule = "security.answered-hold";

    /// <summary>
    /// Decides from the facts. Returns null when everything allows auto-merge, else the reason it is not on.
    /// <paramref name="changedPaths"/> is what <see cref="PathsOf"/> gives; null (not known) is never auto-merged.
    /// </summary>
    public static string? WhyNot(AutoMergeOptions options, string taskId, string diff, IReadOnlyList<string>? changedPaths, string body, string commitMessages, SecondOpinionNotRun? secondOpinionNotRun = null, string? contradictsPerson = null, string? personHold = null)
        => Decide(options, taskId, diff, changedPaths, body, commitMessages, checkRating: false, null, secondOpinionNotRun, contradictsPerson, personHold);

    /// <summary>The same decision plus ADR 0246: only a change rated low shipping risk is merged without a person; a missing, medium or high rating names itself in the reason.</summary>
    public static string? WhyNotRated(AutoMergeOptions options, string taskId, string diff, IReadOnlyList<string>? changedPaths, string body, string commitMessages, ChangeRating? shippingRisk, SecondOpinionNotRun? secondOpinionNotRun = null, string? contradictsPerson = null, string? personHold = null)
        => Decide(options, taskId, diff, changedPaths, body, commitMessages, checkRating: true, shippingRisk, secondOpinionNotRun, contradictsPerson, personHold);

    private static string? Decide(AutoMergeOptions options, string taskId, string diff, IReadOnlyList<string>? changedPaths, string body, string commitMessages, bool checkRating, ChangeRating? shippingRisk, SecondOpinionNotRun? secondOpinionNotRun, string? contradictsPerson, string? personHold)
    {
        // The gate left the change to a person (see PersonHold): never auto-merged, whatever the rules below find.
        if (!string.IsNullOrWhiteSpace(personHold))
        {
            return $"not auto-merged, a person reviews the pull request: {personHold}";
        }

        // ADR 0256: a change that contradicts a person's retry note or recorded answer is never auto-merged.
        if (!string.IsNullOrWhiteSpace(contradictsPerson))
        {
            return $"not auto-merged: the change contradicts a person's note or recorded answer ({contradictsPerson}); a person decides";
        }

        // The paths come from git as a list, not from the diff text, which follows the owner's git settings and quotes some names.
        if (changedPaths is null)
        {
            return "not auto-merged: the list of changed files is not known, a person reviews it";
        }

        // ADR 0252: a change to a built-in needs-person path is held for a person, whatever the project's risk paths say.
        var needsPerson = changedPaths.Where(p => GlobMatcher.IsMatch(p, MergeGate.NeedsPersonPaths)).ToList();
        if (needsPerson.Count > 0)
        {
            return $"not auto-merged: the change touches a path that always needs a person ({string.Join(", ", needsPerson.Take(5))}{(needsPerson.Count > 5 ? ", ..." : string.Empty)}), a person reviews it";
        }

        var risk = changedPaths.Where(p => GlobMatcher.IsMatch(p, options.RiskPaths)).ToList();
        if (risk.Count > 0)
        {
            return $"not auto-merged: the change touches a risk path ({string.Join(", ", risk.Take(5))}{(risk.Count > 5 ? ", ..." : string.Empty)}), a person reviews it";
        }

        if (options.HasPendingAssertionChanges?.Invoke(taskId) == true)
        {
            return "not auto-merged: changed assertions of existing tests wait for a person to approve them";
        }

        // ADR 0246: only a change the reviewer rates low shipping risk is merged without a person.
        if (checkRating && shippingRisk is null)
        {
            return "not auto-merged: the reviewer gave no shipping-risk rating";
        }

        if (checkRating && !string.Equals(shippingRisk!.Level, ChangeRating.Low, StringComparison.Ordinal))
        {
            return $"not auto-merged: the reviewer rates the shipping risk {shippingRisk.Level}" + (string.IsNullOrWhiteSpace(shippingRisk.Reason) ? string.Empty : $" ({shippingRisk.Reason})");
        }

        // ADR 0247: a required second opinion that did not run holds auto-merge, whatever the reason.
        if (secondOpinionNotRun is not null)
        {
            return $"not auto-merged: {secondOpinionNotRun.Line}; a person reads the change without it";
        }

        return Leak(options.LeakPatterns, ("the diff", diff), ("the pull request body", body), ("the commit messages", commitMessages));
    }

    /// <summary>The leak check: each pattern over the diff, the body and the commit messages. A match blocks, and names the pattern and the place, not the matched text.</summary>
    public static string? Leak(IReadOnlyList<string> patterns, params (string Place, string Text)[] places)
    {
        foreach (var pattern in patterns.Where(p => !string.IsNullOrWhiteSpace(p)))
        {
            Regex regex;
            try
            {
                regex = new Regex(pattern, RegexOptions.CultureInvariant | RegexOptions.Multiline, TimeSpan.FromSeconds(2));
            }
            catch (ArgumentException)
            {
                return $"not auto-merged: the leak pattern '{Shorten(pattern)}' is not a valid regular expression";
            }

            foreach (var (place, text) in places)
            {
                try
                {
                    if (regex.IsMatch(text ?? string.Empty))
                    {
                        return $"not auto-merged: the leak pattern '{Shorten(pattern)}' matches in {place}";
                    }
                }
                catch (RegexMatchTimeoutException)
                {
                    return $"not auto-merged: the leak pattern '{Shorten(pattern)}' took too long on {place}";
                }
            }
        }

        return null;
    }

    private static string Shorten(string pattern) => pattern.Length <= 60 ? pattern : pattern[..57] + "...";
}

/// <summary>The ratings of each published task, kept in <c>ratings.json</c> in the project folder of the workspace (ADR 0246).</summary>
public sealed class ChangeRatingStore(string folder)
{
    public const string FileName = "ratings.json";

    private static readonly JsonSerializerOptions Options = SharedFormats.WebJson;
    private static readonly Lock Gate = new();

    private string PathOfFile => Path.Combine(folder, FileName);

    public void Set(string taskId, ChangeRatings ratings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        lock (Gate)
        {
            var data = Read();
            data[taskId] = ratings;
            Directory.CreateDirectory(folder);
            var temp = PathOfFile + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(data, Options));
            File.Move(temp, PathOfFile, overwrite: true);
        }
    }

    public ChangeRatings? Get(string taskId)
    {
        lock (Gate)
        {
            return Read().GetValueOrDefault(taskId);
        }
    }

    public IReadOnlyDictionary<string, ChangeRatings> All()
    {
        lock (Gate)
        {
            return Read();
        }
    }

    private Dictionary<string, ChangeRatings> Read()
    {
        try
        {
            return File.Exists(PathOfFile)
                ? JsonSerializer.Deserialize<Dictionary<string, ChangeRatings>>(File.ReadAllText(PathOfFile), Options) ?? []
                : [];
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return [];
        }
    }
}

/// <summary>The auto-merge decision of each task, kept in <c>auto-merge.json</c> in the project folder of the workspace (ADR 0235).</summary>
public sealed class AutoMergeStore(string folder, TimeSpan? lockWait = null)
{
    public const string FileName = "auto-merge.json";

    private static readonly JsonSerializerOptions Options = SharedFormats.WebJson;
    private static readonly Lock Gate = new();

    /// <summary>The lock file, held around each read-modify-write: a second process (the intake) writes this file too.</summary>
    public const string LockFileName = "auto-merge.json.lock";

    private string PathOfFile => Path.Combine(folder, FileName);

    public void Set(string taskId, AutoMergeDecision decision)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        // The wait for the lock file is outside the lock of this process: readers go on meanwhile.
        using var _ = LockFile();
        lock (Gate)
        {
            Write(taskId, decision);
        }
    }

    /// <summary>Stores <paramref name="next"/> only while the task's decision is still <paramref name="expected"/>.</summary>
    public bool Replace(string taskId, AutoMergeDecision expected, AutoMergeDecision next)
    {
        using var _ = LockFile();
        lock (Gate)
        {
            if (Read().GetValueOrDefault(taskId) != expected)
            {
                return false;
            }

            Write(taskId, next);
            return true;
        }
    }

    private void Write(string taskId, AutoMergeDecision decision)
    {
        var data = Read();
        data[taskId] = decision;
        // A name of its own per writer: two processes never share a temporary file.
        var temp = $"{PathOfFile}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(data, Options));
            File.Move(temp, PathOfFile, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    /// <summary>Takes the lock of all writers, in any process; waits a few seconds for the holder, then throws.</summary>
    private FileStream LockFile()
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, LockFileName);
        var until = TimeProvider.System.GetUtcNow() + (lockWait ?? TimeSpan.FromSeconds(5));
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (TimeProvider.System.GetUtcNow() < until)
            {
                Thread.Sleep(20);
            }
        }
    }

    public AutoMergeDecision? Get(string taskId)
    {
        lock (Gate)
        {
            return Read().GetValueOrDefault(taskId);
        }
    }

    public IReadOnlyDictionary<string, AutoMergeDecision> All()
    {
        lock (Gate)
        {
            return Read();
        }
    }

    private Dictionary<string, AutoMergeDecision> Read()
    {
        try
        {
            return File.Exists(PathOfFile)
                ? JsonSerializer.Deserialize<Dictionary<string, AutoMergeDecision>>(File.ReadAllText(PathOfFile), Options) ?? []
                : [];
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return [];
        }
    }
}
