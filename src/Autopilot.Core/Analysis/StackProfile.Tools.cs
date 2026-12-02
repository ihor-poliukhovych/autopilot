using System.Globalization;
using System.Text.RegularExpressions;

namespace Autopilot.Core.Analysis;

/// <summary>A tool a project needs on the machine, and the version range the repository asks for.</summary>
/// <param name="Name">The check name, for example <c>node</c> or <c>pnpm</c>.</param>
/// <param name="VersionCommand">The command that prints the installed version.</param>
/// <param name="Range">The version range the repository requires (for example <c>&gt;=20 &lt;21</c>); null when nothing says.</param>
/// <param name="Evidence">The file that says the project needs the tool, and where the range comes from.</param>
/// <param name="Fix">What to do when the tool is missing.</param>
public sealed record ToolRequirement(string Name, string VersionCommand, string? Range, string Evidence, string Fix);

public sealed partial class StackFacts
{
    private IReadOnlyList<ToolRequirement>? _tools;

    /// <summary>The tools the project needs on the machine.</summary>
    public IReadOnlyList<ToolRequirement> Tools => _tools ??= StackProfile.RequiredTools(_index, Stacks);
}

public static partial class StackProfile
{
    /// <summary>
    /// The tools a project needs. A folder with no recognised stack, or with .NET in it, needs dotnet, as before.
    /// A Node project needs node and its package manager, with the version range read from package.json engines,
    /// .nvmrc, .node-version, the packageManager field or the pipeline files.
    /// </summary>
    internal static IReadOnlyList<ToolRequirement> RequiredTools(FolderIndex index, IReadOnlyList<DetectedStack> stacks)
    {
        var tools = new List<ToolRequirement>();
        var kinds = stacks.Select(s => s.Kind).ToHashSet(StringComparer.Ordinal);
        if (kinds.Count == 0 || kinds.Contains("dotnet"))
        {
            tools.Add(new ToolRequirement("dotnet", "dotnet --version", null, kinds.Count == 0 ? "No stack was recognised" : "A .NET solution or project file", "Install the .NET 10 SDK from https://dot.net."));
        }

        var nodeStack = stacks.FirstOrDefault(s => s.Kind == "node");
        if (nodeStack is not null)
        {
            var d = nodeStack.Path;
            var manifest = Rel(d, "package.json");
            var node = ReadManifest(index, manifest);
            var (range, from) = NodeRange(index, d, node);
            tools.Add(new ToolRequirement("node", "node --version", range, from is null ? $"{manifest}" : $"{manifest}; version from {from}", "Install Node.js from https://nodejs.org" + (range is null ? "." : $" in a version that matches {range} (a version manager such as nvm or fnm helps).")));
            var manager = PackageManager(index, d, node);
            var managerRange = node.PackageManager is { } pm && pm.StartsWith(manager + "@", StringComparison.Ordinal) ? pm[(manager.Length + 1)..].Split('+')[0] : null;
            managerRange ??= node.Engines.TryGetValue(manager, out var engine) ? engine : null;
            var fix = manager == "npm" ? "npm comes with Node.js; reinstall Node.js." : $"Run 'corepack enable' (comes with Node.js), or install {manager} with 'npm install -g {manager}'.";
            tools.Add(new ToolRequirement(manager, $"{manager} --version", managerRange, ManagerEvidence(index, d, manager), fix));
        }

        if (kinds.Contains("python"))
        {
            var python = stacks.First(s => s.Kind == "python");
            var (pyRange, pyFrom) = PythonHints.RequiredRange(index, python.Path);
            tools.Add(new ToolRequirement("python", "python --version", pyRange, pyFrom ?? "A Python project file",
                "Install Python from https://python.org and put it on PATH" + (pyRange is null ? "." : $" in a version that matches {pyRange} (a virtual environment, or uv, can provide it).")));
        }

        if (kinds.Contains("go"))
        {
            tools.Add(new ToolRequirement("go", "go version", null, "go.mod", "Install Go from https://go.dev."));
        }

        if (kinds.Contains("rust"))
        {
            tools.Add(new ToolRequirement("cargo", "cargo --version", null, "Cargo.toml", "Install Rust from https://rustup.rs."));
        }

        if (kinds.Contains("maven"))
        {
            tools.Add(new ToolRequirement("mvn", "mvn --version", null, "pom.xml", "Install Maven from https://maven.apache.org."));
        }

        if (kinds.Contains("gradle"))
        {
            tools.Add(new ToolRequirement("gradle", "gradle --version", null, "The Gradle build file", "Install Gradle from https://gradle.org."));
        }

        return tools;
    }

    /// <summary>
    /// True when <paramref name="version"/> (for example <c>v20.11.1</c>) is inside <paramref name="range"/>.
    /// Understands the common npm forms: <c>20</c>, <c>20.x</c>, <c>^20.1</c>, <c>~20.1.0</c>, <c>&gt;=18 &lt;21</c>,
    /// <c>18 || 20</c> and <c>18 - 20</c>. Null when the range cannot be read, so the caller does not guess.
    /// </summary>
    public static bool? Satisfies(string version, string range)
    {
        var v = ParseVersion(version);
        if (v is null || string.IsNullOrWhiteSpace(range))
        {
            return null;
        }

        var anyKnown = false;
        foreach (var alternative in range.Split("||", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var ok = SatisfiesAll(v.Value, alternative);
            if (ok == true)
            {
                return true;
            }

            anyKnown |= ok is not null;
        }

        return anyKnown ? false : null;
    }

    private static bool? SatisfiesAll((int, int, int) v, string set)
    {
        var hyphen = HyphenRange().Match(set);
        if (hyphen.Success)
        {
            var low = ParsePartial(hyphen.Groups[1].Value);
            var high = ParsePartial(hyphen.Groups[2].Value);
            if (low is null || high is null)
            {
                return null;
            }

            return Compare(v, low.Value.Floor) >= 0 && Compare(v, high.Value.Ceiling) < 0;
        }

        foreach (var raw in set.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var m = Comparator().Match(raw);
            if (!m.Success)
            {
                return null;
            }

            var op = m.Groups[1].Value;
            var p = ParsePartial(m.Groups[2].Value);
            if (p is null)
            {
                return null;
            }

            var (floor, ceiling, parts) = p.Value;
            var ok = op switch
            {
                ">=" => Compare(v, floor) >= 0,
                ">" => Compare(v, ceiling) >= 0,
                "<=" => Compare(v, ceiling) < 0,
                "<" => Compare(v, floor) < 0,
                "^" => Compare(v, floor) >= 0 && Compare(v, Caret(floor, parts)) < 0,
                "~" => Compare(v, floor) >= 0 && Compare(v, parts >= 2 ? (floor.Item1, floor.Item2 + 1, 0) : (floor.Item1 + 1, 0, 0)) < 0,
                _ => Compare(v, floor) >= 0 && Compare(v, ceiling) < 0,
            };
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    private static (int, int, int) Caret((int, int, int) f, int parts) =>
        f.Item1 > 0 || parts == 1 ? (f.Item1 + 1, 0, 0) : f.Item2 > 0 || parts == 2 ? (0, f.Item2 + 1, 0) : (0, 0, f.Item3 + 1);

    private static int Compare((int, int, int) a, (int, int, int) b) =>
        a.Item1 != b.Item1 ? a.Item1.CompareTo(b.Item1) : a.Item2 != b.Item2 ? a.Item2.CompareTo(b.Item2) : a.Item3.CompareTo(b.Item3);

    /// <summary>A partial version: the lowest version it names, the first version above it, and how many parts were given.</summary>
    private static ((int, int, int) Floor, (int, int, int) Ceiling, int Parts)? ParsePartial(string text)
    {
        var parts = text.Trim().TrimStart('v', 'V').Split('.');
        var numbers = new List<int>();
        foreach (var part in parts)
        {
            if (part is "x" or "X" or "*" || part.Length == 0)
            {
                break;
            }

            var digits = new string([.. part.TakeWhile(char.IsAsciiDigit)]);
            if (digits.Length == 0 || !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
            {
                return null;
            }

            numbers.Add(n);
            if (numbers.Count == 3)
            {
                break;
            }
        }

        if (numbers.Count == 0)
        {
            return parts[0] is "x" or "X" or "*" ? ((0, 0, 0), (int.MaxValue, 0, 0), 0) : null;
        }

        var floor = (numbers[0], numbers.Count > 1 ? numbers[1] : 0, numbers.Count > 2 ? numbers[2] : 0);
        var ceiling = numbers.Count switch
        {
            1 => (numbers[0] + 1, 0, 0),
            2 => (numbers[0], numbers[1] + 1, 0),
            _ => (numbers[0], numbers[1], numbers[2] + 1),
        };
        return (floor, ceiling, numbers.Count);
    }

    private static (int, int, int)? ParseVersion(string text)
    {
        var m = VersionText().Match(text);
        return m.Success
            ? (int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), m.Groups[2].Success ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 0, m.Groups[3].Success ? int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) : 0)
            : null;
    }

    private static (string? Range, string? From) NodeRange(FolderIndex index, string d, NodeManifest node)
    {
        if (node.Engines.TryGetValue("node", out var engines) && !string.IsNullOrWhiteSpace(engines))
        {
            return (engines.Trim(), $"\"engines.node\" in {Rel(d, "package.json")}");
        }

        foreach (var name in new[] { ".nvmrc", ".node-version" })
        {
            foreach (var path in d == "." ? [name] : new[] { Rel(d, name), name })
            {
                if (index.FileExists(path))
                {
                    var text = index.Read(path).Trim().Split('\n')[0].Trim();
                    if (ParsePartial(text) is not null)
                    {
                        return (text.TrimStart('v', 'V'), path);
                    }
                }
            }
        }

        foreach (var pipeline in index.Files.Where(f => (f.Path.StartsWith(".github/workflows/", StringComparison.OrdinalIgnoreCase) && (f.HasExtension(".yml") || f.HasExtension(".yaml")))
            || f.NameIs("azure-pipelines.yml") || f.NameIs(".gitlab-ci.yml")).OrderBy(f => f.Path, StringComparer.Ordinal))
        {
            var m = PipelineNodeVersion().Match(index.Read(pipeline.Path));
            if (m.Success)
            {
                return (m.Groups[1].Value, pipeline.Path);
            }
        }

        return (null, null);
    }

    [GeneratedRegex(@"^\s*(\S+)\s+-\s+(\S+)\s*$")]
    private static partial Regex HyphenRange();

    [GeneratedRegex(@"^(>=|<=|>|<|\^|~|=)?\s*(v?[\dxX*][\w.*]*)$")]
    private static partial Regex Comparator();

    [GeneratedRegex(@"(\d+)(?:\.(\d+))?(?:\.(\d+))?")]
    private static partial Regex VersionText();

    [GeneratedRegex(@"node-version\s*:\s*['""]?([\d][\dxX.]*)", RegexOptions.IgnoreCase)]
    private static partial Regex PipelineNodeVersion();
}
