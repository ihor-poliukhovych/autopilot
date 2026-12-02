using System.Text.RegularExpressions;

namespace Autopilot.Core.Git;

/// <summary>
/// Reads the text of step 1 of the add-project wizard: a folder or a git URL (task 645). Only https and ssh URLs are
/// accepted, and an https URL may not carry a password or token (it would be stored in the clone's settings).
/// </summary>
public static partial class GitUrl
{
    /// <summary>True when the text is meant as a URL (it has a scheme, or the scp form user@host:path), not a folder.</summary>
    public static bool LooksLikeUrl(string? text)
    {
        var t = (text ?? string.Empty).Trim();
        return t.Length > 0 && (SchemePattern().IsMatch(t) || ScpPattern().IsMatch(t));
    }

    /// <summary>The schemes a clone may use. Only the tests of the clone widen it (to a local repository), never a caller from the UI.</summary>
    public static readonly IReadOnlyList<string> AllowedSchemes = ["https", "ssh"];

    /// <summary>What is wrong with the URL, in plain English; null when it can be cloned.</summary>
    public static string? Problem(string? text, IReadOnlyList<string>? schemes = null)
    {
        schemes ??= AllowedSchemes;
        var t = (text ?? string.Empty).Trim();
        if (t.Length == 0)
        {
            return "Type the git URL first.";
        }

        if (t.StartsWith('-') || t.Any(char.IsWhiteSpace) || t.Any(char.IsControl))
        {
            return "That is not a git URL: it has spaces, control characters or starts with a dash.";
        }

        if (ScpPattern().IsMatch(t))
        {
            return NameOf(t) is null ? "The URL does not name a repository." : null;
        }

        if (!Uri.TryCreate(t, UriKind.Absolute, out var uri) || !SchemePattern().IsMatch(t))
        {
            return "That is not a git URL. Use https://host/owner/repo.git or git@host:owner/repo.git, or type a folder path.";
        }

        if (!schemes.Contains(uri.Scheme, StringComparer.Ordinal))
        {
            return $"Only https and ssh URLs can be cloned, not {uri.Scheme}.";
        }

        if (uri.Scheme != "file" && string.IsNullOrEmpty(uri.Host))
        {
            return "The URL has no host name.";
        }

        if (uri.Scheme == "https" && uri.UserInfo.Contains(':', StringComparison.Ordinal))
        {
            return "Do not put a password or token in the URL: it would be stored in the clone. Use your git credentials (credential manager or ssh key) instead.";
        }

        return uri.AbsolutePath.Trim('/').Length == 0 || NameOf(t) is null ? "The URL does not name a repository." : null;
    }

    /// <summary>The folder name a clone gets: the last part of the path without ".git". Null when there is none.</summary>
    public static string? NameOf(string? text)
    {
        var t = (text ?? string.Empty).Trim().TrimEnd('/', '\\');
        var cut = Math.Max(t.LastIndexOf('/'), t.LastIndexOf(':'));
        var name = cut >= 0 ? t[(cut + 1)..] : t;
        if (name.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        return name.Length > 0 && name is not ("." or "..") && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 ? name : null;
    }

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9+.\-]*:(//|:)")]
    private static partial Regex SchemePattern();

    [GeneratedRegex(@"^[A-Za-z0-9._\-]+@[A-Za-z0-9.\-]+:(?!//)[^\s]+$")]
    private static partial Regex ScpPattern();
}
