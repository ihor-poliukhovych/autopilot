namespace Autopilot.Core.Config;

/// <summary>
/// The releases of a project and the rules that tie a task to one: a <c>release:name</c> label wins, then the
/// task's tracker iteration. A task that matches no release has none. Pure logic; no I/O.
/// </summary>
public sealed class ReleaseCatalog(ReleasesConfig? config)
{
    public const string LabelPrefix = "release:";

    /// <summary>The selection that shows every task.</summary>
    public const string All = "all";

    /// <summary>The selection that shows only tasks without a release.</summary>
    public const string None = "none";

    private readonly ReleasesConfig _config = config ?? new ReleasesConfig();

    public IReadOnlyList<ReleaseConfig> Items => _config.Items;

    public bool Any => _config.Items.Count > 0;

    public ReleaseConfig? Find(string? name) =>
        string.IsNullOrWhiteSpace(name) ? null : _config.Items.FirstOrDefault(r => string.Equals(r.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The iteration of the release a person chose; null when none was chosen or the release has no iteration.
    /// Throws <see cref="ArgumentException"/> for a name that is not a defined release.
    /// </summary>
    public string? IterationOfChosen(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var release = Find(name) ?? throw new ArgumentException(
            $"There is no release \"{name.Trim()}\". " + (Any ? $"Defined releases: {string.Join(", ", Items.Select(r => r.Name))}." : "This project defines no releases."));
        return string.IsNullOrWhiteSpace(release.Iteration) ? null : release.Iteration;
    }

    /// <summary>The release in state current; null when none is.</summary>
    public ReleaseConfig? Current => _config.Items.FirstOrDefault(r => r.State == ReleaseStates.Current);

    public ReleaseConfig? DefaultForNewTasks => Find(_config.DefaultForNewTasks);

    /// <summary>
    /// The scope of a pool run, fixed at its start (task 804): the requested release name or "none". With nothing
    /// requested: the current release, or "none" when no release is current, so release work never lands on the base
    /// branch unasked. Null when the project defines no release and nothing is requested. False for an unknown name.
    /// </summary>
    public bool TryRunScope(string? requested, out string? scope)
    {
        if (string.IsNullOrWhiteSpace(requested))
        {
            scope = Any ? Current?.Name ?? None : null;
            return true;
        }

        scope = string.Equals(requested.Trim(), None, StringComparison.OrdinalIgnoreCase) ? None : Find(requested)?.Name;
        return scope is not null;
    }

    /// <summary>The name of the release of a task, or null when it has none.</summary>
    public string? ReleaseOf(IEnumerable<string>? labels, string? iteration)
    {
        foreach (var label in labels ?? [])
        {
            if (label.StartsWith(LabelPrefix, StringComparison.OrdinalIgnoreCase) && Find(label[LabelPrefix.Length..]) is { } byLabel)
            {
                return byLabel.Name;
            }
        }

        if (!string.IsNullOrWhiteSpace(iteration))
        {
            var path = iteration.Trim().Trim('\\', '/');
            var last = path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
            foreach (var release in _config.Items.Where(r => !string.IsNullOrWhiteSpace(r.Iteration)))
            {
                var wanted = release.Iteration!.Trim().Trim('\\', '/');
                if (string.Equals(wanted, path, StringComparison.OrdinalIgnoreCase)
                    || (last is not null && string.Equals(wanted, last, StringComparison.OrdinalIgnoreCase)))
                {
                    return release.Name;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// The branch a run of the task builds on and its draft pull request targets: the branch of the task's release.
    /// Null for a task without a release, which keeps the project's base branch.
    /// </summary>
    public string? BranchOf(IEnumerable<string>? labels, string? iteration) => Find(ReleaseOf(labels, iteration))?.Branch;

    /// <summary>The selection a count uses: null shows everything. "current" is the current release; a name that is not defined shows everything.</summary>
    public string? Resolve(string? selection)
    {
        if (string.IsNullOrWhiteSpace(selection) || string.Equals(selection, All, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (string.Equals(selection, "current", StringComparison.OrdinalIgnoreCase))
        {
            return Current?.Name;
        }

        return string.Equals(selection, None, StringComparison.OrdinalIgnoreCase) ? None : Find(selection)?.Name;
    }

    /// <summary>
    /// The warning for a run whose recorded base ("branch commit", as the run folder keeps it) is not the branch of the
    /// task's own release; null when it matches, when the task has no release, or when no base was recorded.
    /// The tool only warns: nothing is changed.
    /// </summary>
    public string? TargetWarning(string? release, string? recordedBase)
    {
        var wanted = Find(release);
        var branch = recordedBase?.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        return wanted is null || string.IsNullOrEmpty(branch) || string.Equals(branch, wanted.Branch, StringComparison.Ordinal)
            ? null
            : $"The pull request targets {branch}, but the task belongs to release {wanted.Name} ({wanted.Branch}).";
    }

    /// <summary>True when a task of <paramref name="release"/> is shown under <paramref name="selection"/> (null, "all", "none" or a release name).</summary>
    public static bool Matches(string? selection, string? release)
    {
        if (string.IsNullOrWhiteSpace(selection) || string.Equals(selection, All, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.Equals(selection, None, StringComparison.OrdinalIgnoreCase)
            ? release is null
            : string.Equals(selection.Trim(), release, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The label that puts a task in the release, for a person to set by hand.</summary>
    public static string LabelFor(string releaseName) => LabelPrefix + releaseName;

    /// <summary>The labels with the default release added when the task names none and a default is set.</summary>
    public IReadOnlyList<string>? WithDefault(IEnumerable<string>? labels)
    {
        var list = labels?.ToList() ?? [];
        var fallback = DefaultForNewTasks;
        if (fallback is null || list.Any(l => l.StartsWith(LabelPrefix, StringComparison.OrdinalIgnoreCase)))
        {
            return labels?.ToList();
        }

        list.Add(LabelFor(fallback.Name));
        return list;
    }

    /// <summary>What is wrong with the definition, in plain English.</summary>
    public static IReadOnlyList<string> Validate(ReleasesConfig? config)
    {
        var problems = new List<string>();
        if (config is null)
        {
            return problems;
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (release, index) in config.Items.Select((r, i) => (r, i)))
        {
            var at = $"releases.items[{index}]";
            if (string.IsNullOrWhiteSpace(release.Name) || release.Name.Contains(',') || release.Name.Any(char.IsControl))
            {
                problems.Add($"{at}.name is empty or has a comma. A release needs a short name such as \"7.14\".");
            }
            else if (!names.Add(release.Name.Trim()))
            {
                problems.Add($"{at}.name \"{release.Name}\" is used twice. Release names are unique.");
            }

            if (string.IsNullOrWhiteSpace(release.Branch))
            {
                problems.Add($"{at}.branch is empty. Name the branch the release's work targets, for example \"release/7.14\".");
            }

            if (!ReleaseStates.All.Contains(release.State ?? string.Empty, StringComparer.Ordinal))
            {
                problems.Add($"{at}.state is \"{release.State}\". Use one of: {string.Join(", ", ReleaseStates.All)}.");
            }

            if (release.Start is { } start && release.End is { } end && end < start)
            {
                problems.Add($"{at}: the end date is before the start date.");
            }
        }

        if (config.Items.Count(r => r.State == ReleaseStates.Current) > 1)
        {
            problems.Add("releases: more than one release is current. Only one release can be current.");
        }

        if (!string.IsNullOrWhiteSpace(config.DefaultForNewTasks) && !names.Contains(config.DefaultForNewTasks.Trim()))
        {
            problems.Add($"releases.defaultForNewTasks is \"{config.DefaultForNewTasks}\", which is not a defined release.");
        }

        return problems;
    }
}
