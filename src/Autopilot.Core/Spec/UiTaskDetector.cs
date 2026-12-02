using System.Text.RegularExpressions;
using Autopilot.Core.Config;
using Autopilot.Core.Paths;
using Autopilot.Core.Pool;

namespace Autopilot.Core.Spec;

/// <summary>
/// The one place that says whether a task changes how the product looks. The rule (the paths and the words) comes from
/// <see cref="SpecConfig"/> only. The task supplies the values it is checked against: its <c>Paths:</c> line, its title and its labels.
/// The description is never searched for words, so text in a task cannot turn the rule off or on.
/// </summary>
public static class UiTaskDetector
{
    public static bool IsUiTask(SpecConfig config, string? title, string? body, IEnumerable<string>? labels)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!config.Enabled)
        {
            return false;
        }

        var uiPaths = config.UiPaths.Select(p => GlobMatcher.Normalize(p.Trim())).Where(p => p.Length > 0).ToList();
        if (PoolTaskHints.PathsFrom(body ?? string.Empty).Select(GlobMatcher.Normalize).Any(p => TouchesUi(p, uiPaths)))
        {
            return true;
        }

        var words = config.UiWords.Select(w => w.Trim()).Where(w => w.Length > 0).ToList();
        var text = (title ?? string.Empty) + "\n" + string.Join("\n", labels ?? []);
        return words.Any(w => Regex.IsMatch(text, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(w)}(?![\p{{L}}\p{{N}}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
    }

    // A task path (a file or a glob) touches the UI when a UI pattern matches it, or when its folder lies inside the literal folder of a UI pattern.
    private static bool TouchesUi(string taskPath, IReadOnlyList<string> uiPaths)
    {
        if (uiPaths.Count == 0)
        {
            return false;
        }

        if (GlobMatcher.IsMatch(taskPath, uiPaths))
        {
            return true;
        }

        var folder = LiteralFolder(taskPath);
        return uiPaths.Any(ui =>
        {
            var root = LiteralFolder(ui);
            return root.Length > 0 && (folder == root || folder.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase));
        });
    }

    private static string LiteralFolder(string pattern)
    {
        var segments = pattern.Split('/').TakeWhile(s => s.IndexOfAny(['*', '?']) < 0).ToList();
        return string.Join("/", segments).TrimEnd('/');
    }
}
