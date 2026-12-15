using System.Text.RegularExpressions;

namespace Autopilot.Core.Gate.Detectors;

/// <summary>
/// A changed file with the text of its added lines (one entry per line, no diff markers). <c>LineNumbers</c> holds the line
/// number in the new file of each added line, in the same order; null when the numbers are not known.
/// </summary>
public sealed record ChangedFile(string Path, IReadOnlyList<string> AddedLines)
{
    public IReadOnlyList<int>? LineNumbers { get; init; }
}

/// <summary>Minimal input for the deterministic detectors.</summary>
public sealed record DetectorInput(IReadOnlyList<ChangedFile> Files);

/// <summary>A hit of a detector. <c>Line</c> is the line number in the new file when it is known.</summary>
public sealed record DetectorFinding(string DetectorId, string FilePath, string Message, int? Line = null);

public interface IDetector
{
    string Id { get; }
    IReadOnlyList<DetectorFinding> Detect(DetectorInput input);
}

/// <summary>
/// Flags secrets committed in added lines. A literal assignment is judged by its value, never by the name alone (ADR 0183):
/// an http(s) URL without credentials, the standard value of <c>token_type</c> and, in a test path, a value that starts with
/// <c>fake-</c> are not secrets. The finding names the line and shows the value masked.
/// </summary>
public sealed class SecretDetector : IDetector
{
    public const string DetectorId = "secret";
    public string Id => DetectorId;

    private static readonly Regex PrivateKey = new(@"-----BEGIN [A-Z ]*PRIVATE KEY-----", RegexOptions.Compiled);
    private static readonly Regex AwsKey = new(@"\b(AKIA|ASIA)[0-9A-Z]{16}\b", RegexOptions.Compiled);
    // Quoted literal only, so reads like config["password"] or Environment.GetEnvironmentVariable("X") do not match.
    private static readonly Regex Assignment = new(
        @"(?<key>(password|passwd|pwd|token|api[_-]?key|apikey|secret)[A-Za-z0-9_]*)""?\s*[:=]\s*@?""(?<value>[^""\s]{4,})""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex UrlWithCredentials = new(@"^https?://[^/?#@\s:]+:[^/?#@\s]+@", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex UrlSecretParameter = new(
        @"[?&;](token|access_token|api[_-]?key|apikey|key|secret|client_secret|password|pwd|sig|signature)=[^&\s]{8,}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly string[] TokenTypes = ["bearer", "basic", "mac", "dpop", "digest"];

    private readonly IReadOnlyList<string> _testPaths;

    /// <param name="testPaths">The globs of the test files (<c>gate.testPaths</c>): there a value that starts with <c>fake-</c> is not flagged.</param>
    public SecretDetector(IReadOnlyList<string>? testPaths = null) => _testPaths = testPaths ?? [];

    public IReadOnlyList<DetectorFinding> Detect(DetectorInput input)
    {
        var findings = new List<DetectorFinding>();
        foreach (var file in input.Files)
        {
            var inTest = Paths.GlobMatcher.IsMatch(file.Path, _testPaths);
            for (var i = 0; i < file.AddedLines.Count; i++)
            {
                var line = file.AddedLines[i];
                string? what = null;
                string? value = null;
                if (PrivateKey.Match(line) is { Success: true } key) { what = "private key header"; value = key.Value; }
                else if (AwsKey.Match(line) is { Success: true } aws) { what = "AWS access key id"; value = aws.Value; }
                else if (FirstCredential(line, inTest) is { } literal) { what = "literal credential assignment"; value = literal; }
                if (what is null)
                {
                    continue;
                }

                int? number = file.LineNumbers is { } numbers && i < numbers.Count ? numbers[i] : null;
                var where = number is { } n ? $" at line {n}" : string.Empty;
                findings.Add(new DetectorFinding(DetectorId, file.Path, $"Possible committed secret: {what}{where}, value {Mask(value!)}.", number));
            }
        }
        return findings;
    }

    private static string? FirstCredential(string line, bool inTest)
    {
        foreach (Match match in Assignment.Matches(line))
        {
            var value = match.Groups["value"].Value;
            if (!IsCredential(match.Groups["key"].Value, value, inTest))
            {
                continue;
            }

            return value;
        }

        return null;
    }

    private static bool IsCredential(string key, string value, bool inTest)
    {
        if (inTest && value.StartsWith("fake-", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (key.Equals("token_type", StringComparison.OrdinalIgnoreCase) && TokenTypes.Contains(value, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return UrlWithCredentials.IsMatch(value) || UrlSecretParameter.IsMatch(value);
        }

        return true;
    }

    /// <summary>The first two characters and four stars, or four stars for a short value: the value is never printed whole.</summary>
    private static string Mask(string value) =>
        value.Length <= 8 ? $"\"****\" ({value.Length} characters)" : $"\"{value[..2]}****\" ({value.Length} characters)";
}

/// <summary>
/// Flags newly added package references. Narrow definition of "risky": the package is not on the
/// allowlist, or its version is floating (missing, "*", a wildcard like "1.*", or a range that is not
/// an exact pin such as "[1.0,)"). Allowlisted packages with a pinned version are not flagged.
/// </summary>
public sealed class RiskyDependencyDetector : IDetector
{
    public const string DetectorId = "risky-dependency";
    public string Id => DetectorId;

    private static readonly Regex Reference = new(
        @"<PackageReference\s[^>]*?Include\s*=\s*""(?<name>[^""]+)""(?<rest>[^>]*)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Version = new(@"Version\s*=\s*""(?<v>[^""]*)""", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Pinned = new(@"^\[?\d+(\.\d+){0,3}(-[0-9A-Za-z.\-]+)?\]?$", RegexOptions.Compiled);

    private readonly HashSet<string> _allowlist;

    public RiskyDependencyDetector(IEnumerable<string>? allowlist = null)
    {
        _allowlist = new HashSet<string>(allowlist ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<DetectorFinding> Detect(DetectorInput input)
    {
        var findings = new List<DetectorFinding>();
        foreach (var file in input.Files)
        {
            foreach (var line in file.AddedLines)
            {
                var m = Reference.Match(line);
                if (!m.Success) continue;
                var name = m.Groups["name"].Value;
                var rest = m.Groups["rest"].Value;
                var v = Version.Match(rest);
                var version = v.Success ? v.Groups["v"].Value.Trim() : "";
                if (!_allowlist.Contains(name))
                    findings.Add(new DetectorFinding(DetectorId, file.Path, $"New package '{name}' is not on the allowlist."));
                if (!Pinned.IsMatch(version))
                    findings.Add(new DetectorFinding(DetectorId, file.Path, $"Package '{name}' uses a floating or missing version '{version}'."));
            }
        }
        return findings;
    }
}

/// <summary>Flags a changed *Controller.cs when no changed test file references ownership or authorization.</summary>
public sealed class ControllerTestDetector : IDetector
{
    public const string DetectorId = "controller-without-access-test";
    public string Id => DetectorId;

    private static readonly Regex AccessWords = new(@"owner|ownership|authoriz|forbid|\b403\b|\b401\b|unauthori", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public IReadOnlyList<DetectorFinding> Detect(DetectorInput input)
    {
        var controllers = input.Files
            .Where(f => f.Path.EndsWith("Controller.cs", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (controllers.Count == 0) return Array.Empty<DetectorFinding>();

        var covered = input.Files.Any(f => IsTestFile(f.Path) && f.AddedLines.Any(l => AccessWords.IsMatch(l)));
        if (covered) return Array.Empty<DetectorFinding>();

        return controllers
            .Select(c => new DetectorFinding(DetectorId, c.Path, "Controller changed but no changed test references ownership or authorization."))
            .ToList();
    }

    private static bool IsTestFile(string path)
    {
        var p = path.Replace('\\', '/');
        return p.Contains("/tests/", StringComparison.OrdinalIgnoreCase)
            || p.StartsWith("tests/", StringComparison.OrdinalIgnoreCase)
            || p.EndsWith("Tests.cs", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Runs all built-in detectors.</summary>
public static class BuiltInDetectors
{
    public static IReadOnlyList<DetectorFinding> Run(DetectorInput input, IEnumerable<string>? dependencyAllowlist = null, IReadOnlyList<string>? testPaths = null)
    {
        IDetector[] all = { new SecretDetector(testPaths), new RiskyDependencyDetector(dependencyAllowlist), new ControllerTestDetector() };
        return all.SelectMany(d => d.Detect(input)).ToList();
    }
}
