using System.Globalization;
using System.Reflection;

namespace Autopilot.Core.Updates;

/// <summary>The version of this program: the number (for example 0.9.3) and the short commit it was built from, if known.</summary>
public sealed record AppVersion(string Number, string? Commit)
{
    /// <summary>The number without a pre-release part: 0.1.0 for 0.1.0-main.1234.</summary>
    public string BaseNumber => Number.Split('-', 2)[0];

    /// <summary>"0.9.3 (abc1234)", or just the number when the commit is unknown.</summary>
    public string Display => Commit is null ? Number : $"{Number} ({Commit})";

    /// <summary>The version of the Core assembly, which every assembly of the tool shares (see Directory.Build.props).</summary>
    public static AppVersion Current() => Parse(
        typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(AppVersion).Assembly.GetName().Version?.ToString());

    /// <summary>Reads "0.9.3+abc1234def" (the informational version) into number and short commit.</summary>
    public static AppVersion Parse(string? text)
    {
        var value = (text ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            return new AppVersion("0.0.0", null);
        }

        var plus = value.IndexOf('+', StringComparison.Ordinal);
        var number = plus >= 0 ? value[..plus] : value;
        string? commit = null;
        if (plus >= 0)
        {
            var raw = value[(plus + 1)..];
            if (raw.Length > 0 && raw.All(char.IsAsciiHexDigit))
            {
                commit = raw.Length > 7 ? raw[..7] : raw;
            }
        }

        return new AppVersion(number, commit);
    }
}
