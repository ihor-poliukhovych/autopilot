namespace Autopilot.Core.Tasks;

/// <summary>
/// Builds the result per acceptance test (AT) from the implementer's and the reviewer's reports and checks them:
/// a <c>passed</c> or <c>failed</c> must name a test that exists in the diff or the repo, otherwise it is corrected
/// to <c>not-covered</c>. The reviewer's status wins over the implementer's; an AT nobody reported is not-covered.
/// </summary>
public static partial class AtVerifier
{
    private static readonly string[] SourceExtensions =
        [".cs", ".vb", ".fs", ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs", ".py", ".go", ".java", ".kt", ".rs", ".rb", ".php", ".swift", ".scala"];

    private static readonly string[] SkippedFolders = ["bin", "obj", "node_modules", ".git", ".autopilot", ".vs"];

    /// <summary>
    /// The verified result of every AT in <paramref name="acceptanceTests"/>, in order. Null when the task has no AT, so a
    /// task without AT stays as before. <paramref name="testExists"/> says whether a test name is in the repo.
    /// <paramref name="ran"/> are the tests the gate's own run reported (null before the gate has run): a cited test
    /// that is among them with the reported status counts as covered even when its name is not in the diff or the repo.
    /// </summary>
    public static IReadOnlyList<AtResult>? Resolve(
        IReadOnlyList<string> acceptanceTests,
        SelfReview? selfReview,
        ReviewResult? review,
        string diff,
        Func<string, bool> testExists,
        IReadOnlyList<Facts.ReportedTest>? ran = null)
    {
        ArgumentNullException.ThrowIfNull(acceptanceTests);
        ArgumentNullException.ThrowIfNull(testExists);
        var tests = acceptanceTests.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToList();
        if (tests.Count == 0)
        {
            return null;
        }

        var results = new List<AtResult>();
        for (var i = 0; i < tests.Count; i++)
        {
            var fromReview = Find(review?.AcceptanceTestResults, tests, i);
            var fromImplementer = Find(selfReview?.AcceptanceTestResults, tests, i);
            var result = Verify(tests[i], fromReview ?? fromImplementer, diff ?? string.Empty, testExists, ran);
            if (result.Status == AtStatus.NotCovered && fromReview is not null && fromImplementer is not null)
            {
                // The reviewer's entry counts as not covered: the implementer's newer entry may still be covered.
                var other = Verify(tests[i], fromImplementer, diff ?? string.Empty, testExists, ran);
                if (other.Status != AtStatus.NotCovered)
                {
                    result = other;
                }
            }

            results.Add(result);
        }

        return results;
    }

    /// <summary>Checks one reported status. An invented passed or failed, or a manual without a reason, becomes not-covered.</summary>
    public static AtResult Verify(string acceptanceTest, AtResult? reported, string diff, Func<string, bool> testExists, IReadOnlyList<Facts.ReportedTest>? ran = null)
    {
        if (reported is null)
        {
            return new AtResult(acceptanceTest, AtStatus.NotCovered, "no status was reported for this acceptance test");
        }

        var detail = string.IsNullOrWhiteSpace(reported.Detail) ? null : reported.Detail.Trim();
        switch (reported.Status)
        {
            case AtStatus.Passed or AtStatus.Failed:
                var word = AtResult.StatusText(reported.Status);
                if (detail is null)
                {
                    return new AtResult(acceptanceTest, AtStatus.NotCovered, $"{word} was reported without a test name");
                }

                return TestExists(detail, diff, testExists) || RanWithStatus(detail, reported.Status, ran)
                    ? new AtResult(acceptanceTest, reported.Status, detail)
                    : new AtResult(acceptanceTest, AtStatus.NotCovered, $"{word} was reported with test \"{detail}\", which exists neither in the diff nor in the repo");
            case AtStatus.Manual:
                return detail is null
                    ? new AtResult(acceptanceTest, AtStatus.NotCovered, "manual was reported without a reason")
                    : new AtResult(acceptanceTest, AtStatus.Manual, detail);
            default:
                return new AtResult(acceptanceTest, AtStatus.NotCovered, detail);
        }
    }

    /// <summary>
    /// True when a test named in <paramref name="name"/> is in the diff or in the repo. Agents often write prose around
    /// the name ("Tests.Name_of_test. Passed."), so the words that look like test names are tried first; a detail
    /// with none of them is read as one name, whose last part (the method of Class.Method) is looked up.
    /// </summary>
    public static bool TestExists(string name, string diff, Func<string, bool> testExists)
    {
        var candidates = TestNames(name).ToList();
        if (candidates.Count == 0 && SimpleName(name) is { Length: > 0 } simple)
        {
            candidates.Add(simple);
        }

        // A Jest test is a sentence: cite it by its quoted it('...') text or the last part of "describe > it".
        candidates.AddRange(SentenceNames(name).Where(c => !candidates.Contains(c)));
        return candidates.Any(c => diff.Contains(c, StringComparison.Ordinal) || testExists(c));
    }

    /// <summary>
    /// True when the detail contains the full name or the title of a test of the gate's run that has the reported status.
    /// That also proves the test ran, which a lookup in the diff and the repo cannot.
    /// </summary>
    public static bool RanWithStatus(string detail, AtStatus status, IReadOnlyList<Facts.ReportedTest>? ran)
    {
        if (ran is null || status is not (AtStatus.Passed or AtStatus.Failed))
        {
            return false;
        }

        var failed = status == AtStatus.Failed;
        return ran.Any(t => t.Failed == failed
            && ((t.FullName.Length >= MinSentence && detail.Contains(t.FullName, StringComparison.Ordinal))
                || (t.Title.Length >= MinSentence && detail.Contains(t.Title, StringComparison.Ordinal))));
    }

    private const int MinSentence = 8;

    /// <summary>
    /// Names written the way Jest prints or the source holds them: each quoted part (<c>'..'</c>, <c>".."</c>, <c>`..`</c>) and the
    /// last segment after " &gt; " or " &#8250; ", without a trailing "(...)" note and punctuation. Parts shorter than a few words are skipped.
    /// </summary>
    public static IReadOnlyList<string> SentenceNames(string detail)
    {
        var names = new List<string>();
        void Add(string text)
        {
            var clean = text.Trim().TrimEnd('.', ',', ';', ':', '!', '?', ' ');
            if (clean.Length >= MinSentence && !names.Contains(clean))
            {
                names.Add(clean);
            }
        }

        foreach (System.Text.RegularExpressions.Match quoted in QuotedPart().Matches(detail))
        {
            Add(quoted.Groups["q"].Value);
        }

        foreach (var separator in new[] { " > ", " \u203A " })
        {
            var cut = detail.LastIndexOf(separator, StringComparison.Ordinal);
            if (cut < 0)
            {
                continue;
            }

            var segment = detail[(cut + separator.Length)..];
            var paren = segment.IndexOf(" (", StringComparison.Ordinal);
            Add(paren >= 0 ? segment[..paren] : segment);
        }

        return names;
    }

    [System.Text.RegularExpressions.GeneratedRegex("'(?<q>[^'\n]+)'|\"(?<q>[^\"\n]+)\"|`(?<q>[^`\n]+)`")]
    private static partial System.Text.RegularExpressions.Regex QuotedPart();

    /// <summary>
    /// The words of a detail that look like test names, as their last part: a word with an underscore
    /// (Name_of_test, Tests.Name_of_test), or the PascalCase method of a dotted word (Tests.ParsesEveryStatus).
    /// File names (inbox.js) and short dotted words (a.bt) are not test names.
    /// </summary>
    public static IReadOnlyList<string> TestNames(string detail)
    {
        var names = new List<string>();
        foreach (System.Text.RegularExpressions.Match word in TestWord().Matches(detail))
        {
            var parts = word.Value.Split('.');
            var last = parts[^1];
            var looksLikeTest = last.Contains('_', StringComparison.Ordinal)
                || (parts.Length > 1 && char.IsUpper(last[0]) && last.Skip(1).Any(char.IsUpper));
            if (looksLikeTest && !names.Contains(last))
            {
                names.Add(last);
            }
        }

        return names;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*")]
    private static partial System.Text.RegularExpressions.Regex TestWord();

    /// <summary>The last part of a test name: "Ns.Class.Method(args)" gives "Method".</summary>
    public static string SimpleName(string name)
    {
        var text = name.Trim();
        var paren = text.IndexOf('(', StringComparison.Ordinal);
        if (paren > 0)
        {
            text = text[..paren];
        }

        var cut = text.LastIndexOfAny(['.', ':', '/', '\\', '#']);
        return (cut >= 0 ? text[(cut + 1)..] : text).Trim();
    }

    /// <summary>A lookup that searches the source files under <paramref name="root"/> for a test name.</summary>
    public static Func<string, bool> RepoLookup(string root) => name =>
    {
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
        {
            return false;
        }

        return Search(root, name);
    };

    private static bool Search(string folder, string name)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                if (SourceExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase) && File.ReadAllText(file).Contains(name, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            foreach (var sub in Directory.EnumerateDirectories(folder))
            {
                if (!SkippedFolders.Contains(Path.GetFileName(sub), StringComparer.OrdinalIgnoreCase) && Search(sub, name))
                {
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A folder or file that cannot be read does not prove the test exists.
        }

        return false;
    }

    private static AtResult? Find(IReadOnlyList<AtResult>? reported, IReadOnlyList<string> tests, int index)
    {
        if (reported is null or { Count: 0 })
        {
            return null;
        }

        var wanted = Normalize(tests[index]);
        var match = reported.FirstOrDefault(r => Normalize(r.AcceptanceTest) == wanted);
        if (match is not null)
        {
            return match;
        }

        // An agent that paraphrased the text still reported in order: use the position when the counts agree.
        return reported.Count == tests.Count ? reported[index] : null;
    }

    private static string Normalize(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
}
