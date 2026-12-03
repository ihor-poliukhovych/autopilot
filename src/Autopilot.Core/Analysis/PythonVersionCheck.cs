using System.Text.RegularExpressions;

namespace Autopilot.Core.Analysis;

/// <summary>A Python version a repository asks for, and the file that says so.</summary>
/// <param name="Range">The range in the form <see cref="StackProfile.Satisfies"/> reads, for example <c>&gt;=3.14</c>.</param>
/// <param name="Shown">The requirement as written in the file.</param>
/// <param name="Source">The file it comes from.</param>
public sealed record PythonRequirement(string Range, string Shown, string Source);

/// <summary>
/// Compares what the repository asks for (requires-python in pyproject.toml, .python-version, requires-python in
/// uv.lock) with the interpreter found, so the wizard can warn before the long build and test check runs.
/// </summary>
public static partial class PythonVersionCheck
{
    /// <summary>Every requirement the files in <paramref name="folder"/> state. Reads files only.</summary>
    public static IReadOnlyList<PythonRequirement> Requirements(string folder)
    {
        var found = new List<PythonRequirement>();
        Add(found, Path.Combine(folder, "pyproject.toml"), "pyproject.toml", RequiresPython());
        var pin = Path.Combine(folder, ".python-version");
        if (SafeRead(pin) is { } pinned)
        {
            var first = pinned.Split('\n')[0].Trim();
            var m = PinVersion().Match(first);
            if (m.Success)
            {
                found.Add(new PythonRequirement($"{m.Groups[1].Value}.{m.Groups[2].Value}", first, ".python-version"));
            }
        }

        Add(found, Path.Combine(folder, "uv.lock"), "uv.lock", RequiresPython());
        return found;
    }

    /// <summary>
    /// The first requirement the found interpreter does not meet, as a plain sentence; null when all are met, when the
    /// version could not be read, or when no file asks for one.
    /// </summary>
    public static string? Warning(IReadOnlyList<PythonRequirement> requirements, string? foundVersion)
    {
        ArgumentNullException.ThrowIfNull(requirements);
        if (string.IsNullOrWhiteSpace(foundVersion))
        {
            return null;
        }

        var version = VersionOnly().Match(foundVersion) is { Success: true } v ? v.Value : foundVersion.Trim();
        var wrong = requirements.Where(r => StackProfile.Satisfies(version, r.Range) == false).ToList();
        if (wrong.Count == 0)
        {
            return null;
        }

        var asks = string.Join("; ", wrong.Select(r => $"{r.Source} asks for Python {r.Shown}"));
        return $"The Python found is {version}, but {asks}. The install and the tests will fail on this interpreter.";
    }

    private static void Add(List<PythonRequirement> found, string path, string source, Regex pattern)
    {
        var text = SafeRead(path);
        if (text is null)
        {
            return;
        }

        var m = pattern.Match(text);
        if (!m.Success)
        {
            return;
        }

        var shown = m.Groups[1].Value.Trim();
        var range = ToRange(shown);
        if (range is not null)
        {
            found.Add(new PythonRequirement(range, shown, source));
        }
    }

    /// <summary>A PEP 440 specifier ("&gt;=3.14,&lt;3.15", "~=3.12", "==3.12.*") in the form the range reader knows; null when it cannot be.</summary>
    internal static string? ToRange(string spec)
    {
        var parts = new List<string>();
        foreach (var raw in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var part = raw.Replace(" ", string.Empty, StringComparison.Ordinal);
            if (part.StartsWith("~=", StringComparison.Ordinal))
            {
                var v = part[2..].Split('.');
                if (v.Length < 2 || !int.TryParse(v[0], out var major))
                {
                    return null;
                }

                parts.Add($">={part[2..]}");
                parts.Add($"<{major + 1}");
            }
            else if (part.StartsWith("!=", StringComparison.Ordinal) || part.StartsWith("===", StringComparison.Ordinal))
            {
                return null;
            }
            else if (part.StartsWith("==", StringComparison.Ordinal))
            {
                parts.Add(part[1..]);
            }
            else
            {
                parts.Add(part);
            }
        }

        return parts.Count == 0 ? null : string.Join(' ', parts);
    }

    private static string? SafeRead(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"^requires-python\s*=\s*[""']([^""']+)[""']", RegexOptions.Multiline)]
    private static partial Regex RequiresPython();

    [GeneratedRegex(@"^(\d+)\.(\d+)")]
    private static partial Regex PinVersion();

    [GeneratedRegex(@"\d+(\.\d+){0,2}")]
    private static partial Regex VersionOnly();
}
