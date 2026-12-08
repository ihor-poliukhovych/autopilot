namespace Autopilot.Core.Config;

/// <summary>
/// The releases of a project and the rules that tie a task to one: a <c>release:name</c> label wins, then the
/// task's tracker iteration. A task that matches no release has none. Pure logic; no I/O.
/// </summary>
public sealed class ReleaseCatalog
{
    public const string LabelPrefix = "release:";

    /// <summary>The selection that shows every task.</summary>
    public const string All = "all";

    /// <summary>The selection that shows only tasks without a release.</summary>
    public const string None = "none";

    private readonly ReleasesConfig _config;
    private readonly IReadOnlyList<ReleaseConfig> _items;
    private readonly IReadOnlyList<ReleaseConfig> _discovered;

    /// <param name="config">The releases defined by hand.</param>
    /// <param name="discovered">Releases found from branches (see <see cref="Discover"/>). A hand-defined release with the same name or branch wins.</param>
    public ReleaseCatalog(ReleasesConfig? config, IEnumerable<ReleaseConfig>? discovered = null)
    {
        _config = config ?? new ReleasesConfig();
        var kept = new List<ReleaseConfig>();
        foreach (var release in discovered ?? [])
        {
            var taken = _config.Items.Concat(kept).Any(r =>
                string.Equals(r.Name, release.Name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(r.Branch, release.Branch, StringComparison.OrdinalIgnoreCase));
            if (!taken)
            {
                kept.Add(release with { State = ReleaseStates.Upcoming });
            }
        }

        _discovered = kept;
        _items = kept.Count == 0 ? _config.Items : [.. _config.Items, .. kept];
    }

    /// <summary>
    /// The catalog of a project: its hand-defined releases plus, when <c>releases.branchPattern</c> is set, one release for
    /// every remote branch the repository already knows that matches it. Reads no network.
    /// </summary>
    public static ReleaseCatalog For(ReleasesConfig? config, string repositoryFolder, Git.IRemoteBranchReader? reader = null) =>
        string.IsNullOrWhiteSpace(config?.BranchPattern) || ValidatePattern(config.BranchPattern) is not null
            ? new ReleaseCatalog(config)
            : new ReleaseCatalog(config, Discover(config.BranchPattern, (reader ?? new Git.LibGitRemoteBranchReader()).ReadOriginBranches(repositoryFolder)));

    /// <summary>The hand-defined and discovered releases, in that order.</summary>
    public IReadOnlyList<ReleaseConfig> Items => _items;

    public bool Any => _items.Count > 0;

    /// <summary>True when the release came from a branch that matches <c>releases.branchPattern</c> and not from the settings list.</summary>
    public bool IsDiscovered(ReleaseConfig release) => _discovered.Contains(release);

    public ReleaseConfig? Find(string? name) =>
        string.IsNullOrWhiteSpace(name) ? null : _items.FirstOrDefault(r => string.Equals(r.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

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

    /// <summary>The release in state current; null when none is. A discovered release is never current.</summary>
    public ReleaseConfig? Current => _config.Items.FirstOrDefault(r => r.State == ReleaseStates.Current);

    /// <summary>The release new tasks get. Only a hand-defined release can be it.</summary>
    public ReleaseConfig? DefaultForNewTasks =>
        string.IsNullOrWhiteSpace(_config.DefaultForNewTasks) ? null : _config.Items.FirstOrDefault(r => string.Equals(r.Name, _config.DefaultForNewTasks.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// One upcoming release for each branch that matches <paramref name="pattern"/> (a ref glob with one <c>*</c>). The name is
    /// the part the <c>*</c> matched. The star does not cross a slash, as in git's ref globs.
    /// </summary>
    public static IReadOnlyList<ReleaseConfig> Discover(string pattern, IEnumerable<string> branches)
    {
        var star = pattern.IndexOf('*', StringComparison.Ordinal);
        if (star < 0 || ValidatePattern(pattern) is not null)
        {
            return [];
        }

        var head = pattern[..star];
        var tail = pattern[(star + 1)..];
        var found = new List<ReleaseConfig>();
        foreach (var branch in branches.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (branch.Length > head.Length + tail.Length
                && branch.StartsWith(head, StringComparison.Ordinal)
                && branch.EndsWith(tail, StringComparison.Ordinal))
            {
                var name = branch[head.Length..^tail.Length];
                if (!name.Contains('/', StringComparison.Ordinal) && !name.Contains(',', StringComparison.Ordinal))
                {
                    found.Add(new ReleaseConfig { Name = name, Branch = branch, State = ReleaseStates.Upcoming });
                }
            }
        }

        return found;
    }

    /// <summary>What is wrong with a branch pattern, or null when it is fine: a git ref glob with exactly one <c>*</c>.</summary>
    public static string? ValidatePattern(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return "releases.branchPattern is empty. Give a branch pattern such as \"release/*\", or remove the setting to define releases only by hand.";
        }

        var bad = pattern.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || "~^:?[\\,".Contains(c, StringComparison.Ordinal))
            || pattern.Contains("..", StringComparison.Ordinal) || pattern.Contains("//", StringComparison.Ordinal)
            || pattern.StartsWith('/') || pattern.EndsWith('/') || pattern.StartsWith('-') || pattern.EndsWith('.')
            || pattern.Contains("@{", StringComparison.Ordinal);
        if (bad)
        {
            return $"releases.branchPattern \"{pattern}\" is not a valid git branch pattern. Use letters, digits, \"/\", \"-\", \"_\" and \".\" with one \"*\", for example \"release/*\".";
        }

        return pattern.Count(c => c == '*') != 1
            ? $"releases.branchPattern \"{pattern}\" needs exactly one wildcard (*), which stands for the release name, for example \"release/*\"."
            : null;
    }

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

        if (config.BranchPattern is not null && ValidatePattern(config.BranchPattern) is { } patternProblem)
        {
            problems.Add(patternProblem);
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
