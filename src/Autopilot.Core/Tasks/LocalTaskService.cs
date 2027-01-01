using System.Globalization;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Pool;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Tasks;

/// <summary>A task without its text (see <see cref="LocalTaskService.Refs"/>).</summary>
public sealed record LocalTaskRef(int Number, string Title, bool Closed, IReadOnlyList<string> Labels, string? ExternalId);

public sealed record LocalTask(
    int Number,
    string Title,
    string Body,
    bool Closed,
    IReadOnlyList<string> Labels,
    string? ExternalId,
    string? ExternalUrl,
    string Author,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ClosedAt,
    int? ParentNumber = null)
{
    public string Id => Number.ToString(CultureInfo.InvariantCulture);

    public string State => Closed ? LocalTaskService.ClosedState : LocalTaskService.OpenState;

    /// <summary>The acceptance tests a person wrote in the "## Acceptance tests" section of the body, in order.</summary>
    public IReadOnlyList<string> AcceptanceTests => AcceptanceTestsSection.Parse(Body).Items;

    /// <summary>The body without the acceptance tests section.</summary>
    public string UserStory => AcceptanceTestsSection.Parse(Body).Story;
}

/// <summary>The kinds of a task group, stored as a label "kind:&lt;name&gt;".</summary>
public static class TaskKinds
{
    public const string Prefix = "kind:";

    public static readonly IReadOnlyList<string> All = ["epic", "feature", "sprint", "release"];

    /// <summary>The kind in a label list, or null when there is no valid kind label.</summary>
    public static string? FromLabels(IEnumerable<string> labels) =>
        labels.Where(l => l.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            .Select(l => l[Prefix.Length..].Trim().ToLowerInvariant())
            .FirstOrDefault(All.Contains);
}

/// <summary>A task with its children. A task with at least one child is a group.</summary>
public sealed record TaskNode(LocalTask Task, IReadOnlyList<TaskNode> Children)
{
    public bool IsGroup => Children.Count > 0;

    public string? Kind => TaskKinds.FromLabels(Task.Labels);
}

public sealed record TaskComment(long Id, int TaskNumber, string Author, string Body, DateTimeOffset CreatedAt, bool Synced);

/// <summary>One entry in a task's history: a change by a person or a result of the agent.</summary>
public sealed record TaskHistoryEntry(long Id, int TaskNumber, string Kind, string Summary, string? Detail, DateTimeOffset CreatedAt, bool Synced);

public sealed record LocalTaskDetail(LocalTask Task, IReadOnlyList<TaskComment> Comments, IReadOnlyList<TaskHistoryEntry> History);

/// <summary>An item to create or update from outside (a tracker or a task file).</summary>
public sealed record TaskImport(string ExternalId, string Title, string Body, IReadOnlyList<string> Labels, bool Closed, string? Url = null, int? Number = null);

public enum ImportOutcome
{
    Created,
    Updated,
    Unchanged,
}

/// <summary>
/// Tasks of one project, kept in the workspace database. This is the hub model: a project without a tracker
/// uses it directly, and a tracker adapter (<see cref="IWorkItemTracker"/>) syncs to it. Numbers are per project,
/// start at 1 and are never reused. The logic lives here so the CLI and the web UI share it.
/// </summary>
public sealed class LocalTaskService(Workspace.Workspace workspace, string projectKey)
{
    /// <summary>The workspace this service reads and writes.</summary>
    public Workspace.Workspace Workspace => workspace;

    /// <summary>The key of the project whose tasks this service keeps.</summary>
    public string ProjectKey => projectKey;

    public const string OpenState = "open";
    public const string ClosedState = "closed";
    public const int MaxTitleLength = 300;

    /// <summary>History kinds written by the service and the agent.</summary>
    public static class HistoryKind
    {
        public const string Created = "created";
        public const string Imported = "imported";
        public const string Updated = "updated";
        public const string Closed = "closed";
        public const string Reopened = "reopened";
        public const string Labels = "labels";
        public const string Triage = "triage";
        public const string Gate = "gate";
        public const string Draft = "draft";
        public const string Split = "split";
        public const string Webhook = "webhook";
        public const string Pool = "pool";
        public const string WriteBack = "write-back";
    }

    /// <summary>The lifecycle events of this project's tasks (ADR 0110).</summary>
    public Autopilot.Core.Sync.TaskEventLog Events => Autopilot.Core.Sync.TaskEventLog.For(workspace, projectKey);

    /// <summary>The images of this project's task descriptions.</summary>
    public TaskAttachments Attachments => TaskAttachments.For(workspace, projectKey);

    /// <summary>The goal checks of this project's tasks (D-071).</summary>
    public GoalCheckStore GoalChecks => new(workspace, projectKey);

    /// <summary>
    /// Creates a task. In a local project with <c>tasks.autoGroup</c> on, a title with a Conventional Commits scope puts
    /// it in the group of that name (<see cref="TaskGrouping.PlaceNew"/>). Use <see cref="AddChild"/> to give a parent.
    /// </summary>
    public LocalTask Add(string title, string? body = null, IEnumerable<string>? labels = null, string? author = null)
    {
        var text = body ?? string.Empty;
        var (externalId, url) = IntakeIssueOf(text);
        return AutoGroup(Create(RequireTitle(title), text, NormalizeLabels(labels), author ?? DefaultAuthor(), externalId, url, false, HistoryKind.Created, "Task created."));
    }

    // A body that links an issue of the configured intake repository gives the task that issue's external id, so the
    // intake does not import the same issue again. Unreadable settings, no repository or no link: no external id.
    private (string? ExternalId, string? Url) IntakeIssueOf(string body)
    {
        if (!body.Contains("github.com", StringComparison.OrdinalIgnoreCase)
            || new ProjectRegistry(workspace).Get(projectKey) is not { } project)
        {
            return (null, null);
        }

        string? repository;
        try
        {
            repository = ConfigLoader.Load(project.RepositoryFolder, workspace.ProjectFolder(project.Key)).Intake.Github.Repository?.Trim();
        }
        catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException)
        {
            return (null, null);
        }

        if (!GithubIntakeConfig.IsRepository(repository))
        {
            return (null, null);
        }

        var match = System.Text.RegularExpressions.Regex.Match(body, IssueLinkPattern(repository!, @"(\d+)"),
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        var number = match.Success ? match.Groups[1].Value.TrimStart('0') : string.Empty;
        if (number.Length == 0)
        {
            return (null, null);
        }

        var externalId = $"github:{repository!.ToLowerInvariant()}#{number}";
        return FindByExternalId(externalId) is not null ? (null, null) : (externalId, $"https://github.com/{repository}/issues/{number}");
    }

    private static string IssueLinkPattern(string repository, string number) =>
        @"https://github\.com/" + System.Text.RegularExpressions.Regex.Escape(repository) + "/issues/" + number + @"(?!\d)";

    /// <summary>
    /// A task without an external id (open or closed) whose body or link field holds the URL of this issue
    /// (<c>https://github.com/owner/repo/issues/N</c>, any case, with or without a trailing slash), or null.
    /// A longer number (45 against 453) or another repository does not match.
    /// </summary>
    public LocalTask? FindByIssueLink(string repository, int number)
    {
        var n = number.ToString(CultureInfo.InvariantCulture);
        var regex = new System.Text.RegularExpressions.Regex(IssueLinkPattern(repository.Trim(), n),
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        using var connection = workspace.Open();
        // The SQL filter only narrows the rows (LIKE ignores ASCII case, and _ is a wildcard); the regex decides.
        var like = $"%github.com/{repository.Trim()}/issues/{n}%";
        return Db.Query(connection, ReadTask,
                $"{Select} WHERE project_key = $k AND external_id IS NULL AND (body LIKE $p OR external_url LIKE $p) ORDER BY number",
                ("$k", projectKey), ("$p", like))
            .FirstOrDefault(t => regex.IsMatch(t.Body) || (t.ExternalUrl is not null && regex.IsMatch(t.ExternalUrl)));
    }

    internal const string GroupCreatedSummary = "Group created.";

    /// <summary>Creates a task that is to hold others. It is never put inside another group.</summary>
    internal LocalTask AddGroup(string title) =>
        Create(RequireTitle(title), string.Empty, [], DefaultAuthor(), null, null, false, HistoryKind.Created, GroupCreatedSummary);

    /// <summary>
    /// The copy's number for a number a person typed. With <c>tasks.numbers: tracker</c> a number that is the tracker id of a
    /// copy names that copy; any other number is taken as the copy's own number (the tracker id wins when both exist).
    /// </summary>
    public int ResolveNumber(int given) =>
        TrackerNumbersAreOn() && FindByExternalId(given.ToString(CultureInfo.InvariantCulture)) is { } copy ? copy.Number : given;

    /// <summary>The number to show for a task: the tracker id of a copy when <c>tasks.numbers</c> is <c>tracker</c>, else its own number.</summary>
    public string DisplayNumber(LocalTask task) =>
        TrackerNumbersAreOn() && task.ExternalId is { } external && TryParseNumber(external, out _) ? external : task.Id;

    private bool TrackerNumbersAreOn()
    {
        if (new ProjectRegistry(workspace).Get(projectKey) is not { } project || project.TaskSource == ProjectRegistry.LocalSource)
        {
            return false;
        }

        try
        {
            return TaskNumbers.IsTracker(ConfigLoader.Load(project.RepositoryFolder, workspace.ProjectFolder(project.Key)).Tasks?.Numbers);
        }
        catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private LocalTask AutoGroup(LocalTask task) => AutoGroupIsOn() ? TaskGrouping.PlaceNew(this, task) : task;

    // Only a registered project that keeps its tasks here is grouped. Settings that cannot be read place nothing:
    // creating the task must not fail because of them.
    private bool AutoGroupIsOn()
    {
        if (new ProjectRegistry(workspace).Get(projectKey) is not { TaskSource: ProjectRegistry.LocalSource } project)
        {
            return false;
        }

        try
        {
            return ConfigLoader.Load(project.RepositoryFolder, workspace.ProjectFolder(project.Key)).Tasks?.AutoGroup ?? true;
        }
        catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Changes the title and body of a task. A null part is left as it is. Returns false when nothing changed.
    /// A changed text makes stored triage stale (it is matched by a hash of the text).
    /// </summary>
    public bool Update(int number, string? title, string? body, string? author = null)
    {
        using var connection = workspace.Open();
        using var transaction = Autopilot.Core.Workspace.Workspace.BeginWrite(connection);
        var task = RequireTask(connection, number);
        var newTitle = title is null ? task.Title : RequireTitle(title);
        var newBody = body ?? task.Body;
        if (newTitle == task.Title && newBody == task.Body)
        {
            return false;
        }

        var now = TimeProvider.System.GetUtcNow();
        Db.Execute(connection, "UPDATE tasks SET title = $title, body = $body, updated_at = $t WHERE project_key = $k AND number = $n",
            ("$title", newTitle), ("$body", newBody), ("$t", Db.Stamp(now)), ("$k", projectKey), ("$n", number));
        AddHistory(connection, number, HistoryKind.Updated, $"Text changed by {author ?? DefaultAuthor()}.", null, now);
        transaction.Commit();
        return true;
    }

    /// <summary>
    /// Changes the title of an existing task for an outside tool. Refuses (and changes nothing) a task that does not
    /// exist, is closed or merged, or is being worked on by a live pool run. Leaves a history line naming
    /// <paramref name="by"/> (default: the CLI user) and what changed. Returns the task after the change.
    /// </summary>
    public LocalTask UpdateTask(int number, string? title, string? by = null, string? description = null, AcceptanceTestsChange? at = null)
    {
        var who = string.IsNullOrWhiteSpace(by) ? DefaultAuthor() : by.Trim();
        using var connection = workspace.Open();
        using var transaction = Autopilot.Core.Workspace.Workspace.BeginWrite(connection);
        var task = RequireTask(connection, number);
        if (task.Closed || new PoolRunEventStore(workspace, projectKey).MergedTaskIds().Contains(task.Id, StringComparer.Ordinal))
        {
            throw new WorkspaceException($"Task {number} is closed or merged; it cannot be changed.");
        }

        var state = new PoolStateStore(workspace, projectKey);
        if (state.Slots().Any(s => s.State == "running" && s.WorkItemId == task.Id)
            && state.IsRunAlive(TimeProvider.System.GetUtcNow(), PoolStateStore.DefaultStaleAfter, ProjectRunLock.IsAlive, Environment.ProcessId))
        {
            throw new WorkspaceException($"Task {number} is being worked on right now; it cannot be changed until the run ends.");
        }

        var changes = new List<string>();
        var now = TimeProvider.System.GetUtcNow();
        if (title is not null)
        {
            var newTitle = RequireTitle(title);
            if (newTitle != task.Title)
            {
                Db.Execute(connection, "UPDATE tasks SET title = $title, updated_at = $t WHERE project_key = $k AND number = $n",
                    ("$title", newTitle), ("$t", Db.Stamp(now)), ("$k", projectKey), ("$n", number));
                changes.Add($"title changed from \"{task.Title}\" to \"{newTitle}\"");
            }
        }

        if (description is not null)
        {
            // Only the story changes; the AT section stays as it is.
            var (story, items) = AcceptanceTestsSection.Parse(task.Body);
            var newStory = description.Trim();
            if (newStory != story)
            {
                var newBody = AcceptanceTestsSection.Compose(newStory, items);
                Db.Execute(connection, "UPDATE tasks SET body = $body, updated_at = $t WHERE project_key = $k AND number = $n",
                    ("$body", newBody), ("$t", Db.Stamp(now)), ("$k", projectKey), ("$n", number));
                changes.Add("description changed");
                task = RequireTask(connection, number);
            }
        }

        if (at is not null && !at.IsEmpty)
        {
            var (atStory, current) = AcceptanceTestsSection.Parse(task.Body);
            var (list, what) = at.Apply(current);
            if (!list.SequenceEqual(current))
            {
                Db.Execute(connection, "UPDATE tasks SET body = $body, updated_at = $t WHERE project_key = $k AND number = $n",
                    ("$body", AcceptanceTestsSection.Compose(atStory, list)), ("$t", Db.Stamp(now)), ("$k", projectKey), ("$n", number));
                changes.Add(what);
            }
        }

        if (changes.Count > 0)
        {
            AddHistory(connection, number, HistoryKind.Updated, $"Updated by {who}: {string.Join("; ", changes)}.", null, now);
        }

        transaction.Commit();
        return GetCore(connection, number)!;
    }

    /// <summary>The version of a task: the number of its history entries. Every change adds an entry, so it grows with each change.</summary>
    public int Version(int number)
    {
        using var connection = workspace.Open();
        RequireTask(connection, number);
        return VersionCore(connection, number);
    }

    private int VersionCore(SqliteConnection connection, int number) =>
        Convert.ToInt32(Db.Query(connection, r => r.GetInt64(0),
            "SELECT COUNT(*) FROM task_history WHERE project_key = $k AND task_number = $n", ("$k", projectKey), ("$n", number)).Single(), CultureInfo.InvariantCulture);

    /// <summary>
    /// Saves title, text, labels, paths, parent and state in one call and returns the new version. Input is checked
    /// first and a stale <see cref="TaskSave.ExpectedVersion"/> throws <see cref="TaskVersionConflictException"/>;
    /// in both cases nothing is changed.
    /// </summary>
    public int Save(int number, TaskSave save, string? author = null)
    {
        var wantClosed = save.State switch
        {
            null => (bool?)null,
            var s when string.Equals(s, OpenState, StringComparison.Ordinal) => false,
            var s when string.Equals(s, ClosedState, StringComparison.Ordinal) => true,
            var s => throw new ArgumentException($"The state must be '{OpenState}' or '{ClosedState}', not '{s}'."),
        };
        if (save.Title is not null)
        {
            RequireTitle(save.Title);
        }

        var task = Get(number) ?? throw new WorkspaceException($"There is no task {number} in project {projectKey}.");
        if (save.ExpectedVersion is { } yours && Version(number) is var current && current != yours)
        {
            throw new TaskVersionConflictException(current, yours);
        }

        if (save.SetParent)
        {
            SetParent(number, save.ParentNumber);
        }

        var body = save.Paths is null ? save.Body : TaskPaths.Apply(save.Body ?? task.Body, save.Paths);
        Update(number, save.Title, body, author);
        if (save.Labels is not null)
        {
            var wanted = save.Labels.SelectMany(l => l.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();
            var existing = Get(number)!.Labels;
            ChangeLabels(number, wanted, existing.Where(c => !wanted.Contains(c, StringComparer.OrdinalIgnoreCase)));
        }

        if (wantClosed is { } closed)
        {
            SetState(number, closed, author, null);
        }

        return Version(number);
    }

    public IReadOnlyList<LocalTask> List(bool includeClosed = false, string? label = null)
    {
        using var connection = workspace.Open();
        var tasks = Db.Query(connection, ReadTask,
            $"{Select} WHERE project_key = $k {(includeClosed ? string.Empty : "AND state = 'open'")} ORDER BY number", ("$k", projectKey));
        return label is null
            ? tasks
            : tasks.Where(t => t.Labels.Contains(label, StringComparer.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>
    /// Every task without its text: what a page that only counts and names tasks needs, so it does not load all bodies.
    /// </summary>
    public IReadOnlyList<LocalTaskRef> Refs()
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => new LocalTaskRef(r.GetInt32(0), r.GetString(1), r.GetString(2) != OpenState,
                System.Text.Json.JsonSerializer.Deserialize<List<string>>(r.GetString(3)) ?? [], Db.StringOrNull(r, 4)),
            "SELECT number, title, state, labels_json, external_id FROM tasks WHERE project_key = $k ORDER BY number", ("$k", projectKey));
    }

    /// <summary>The tasks created as children of a task (see <see cref="AddChild"/>), in number order.</summary>
    public IReadOnlyList<LocalTask> Children(int parentNumber)
    {
        using var connection = workspace.Open();
        return ChildrenCore(connection, parentNumber);
    }

    /// <summary>Creates a task linked to a parent task. The parent must exist. A parent with <c>security</c> passes it on.</summary>
    public LocalTask AddChild(int parentNumber, string title, string? body = null, IEnumerable<string>? labels = null, string? author = null)
    {
        IReadOnlyList<string> parentLabels;
        using (var connection = workspace.Open())
        {
            parentLabels = RequireTask(connection, parentNumber).Labels;
        }

        return Create(RequireTitle(title), body ?? string.Empty, NormalizeLabels(DerivedSecurityLabel.For(parentLabels, labels)), author ?? DefaultAuthor(), null, null, false,
            HistoryKind.Created, $"Task created as part of #{parentNumber}.", parentNumber);
    }

    /// <summary>
    /// Sets or clears (null) the parent of a task and returns the updated task. An unknown task or parent, the task
    /// itself, or a descendant of the task (a cycle) is rejected and nothing changes.
    /// </summary>
    public LocalTask SetParent(int number, int? parentNumber)
    {
        using var connection = workspace.Open();
        using var transaction = Autopilot.Core.Workspace.Workspace.BeginWrite(connection);
        var task = RequireTask(connection, number);
        if (parentNumber is { } parent)
        {
            RequireTask(connection, parent);
            if (parent == number)
            {
                throw new WorkspaceException($"Task {number} cannot be its own parent.");
            }

            // Walk up from the new parent; reaching the task means the parent is a descendant of it.
            var seen = new HashSet<int>();
            for (int? at = parent; at is { } current && seen.Add(current); at = GetCore(connection, current)?.ParentNumber)
            {
                if (current == number)
                {
                    throw new WorkspaceException($"Task {parent} is a descendant of task {number}; it cannot be its parent.");
                }
            }
        }

        if (task.ParentNumber != parentNumber)
        {
            var now = TimeProvider.System.GetUtcNow();
            Db.Execute(connection, "UPDATE tasks SET parent_number = $p, updated_at = $t WHERE project_key = $k AND number = $n",
                ("$p", parentNumber), ("$t", Db.Stamp(now)), ("$k", projectKey), ("$n", number));
            AddHistory(connection, number, HistoryKind.Updated, parentNumber is null ? "Parent cleared." : $"Parent set to #{parentNumber}.", null, now);
        }

        transaction.Commit();
        return GetCore(connection, number)!;
    }

    /// <summary>Deletes a task that has no children, with its comments and history. Used to remove a group made by automatic grouping.</summary>
    public bool DeleteChildless(int number)
    {
        using var connection = workspace.Open();
        using var transaction = Autopilot.Core.Workspace.Workspace.BeginWrite(connection);
        if (GetCore(connection, number) is null || ChildrenCore(connection, number).Count > 0)
        {
            return false;
        }

        foreach (var table in new[] { "task_comments WHERE project_key = $k AND task_number", "task_history WHERE project_key = $k AND task_number", "tasks WHERE project_key = $k AND number" })
        {
            Db.Execute(connection, $"DELETE FROM {table} = $n", ("$k", projectKey), ("$n", number));
        }

        transaction.Commit();
        return true;
    }

    /// <summary>All tasks of the project as a tree: tasks without a parent are roots, children are ordered by number.</summary>
    public IReadOnlyList<TaskNode> Tree()
    {
        using var connection = workspace.Open();
        var all = Db.Query(connection, ReadTask, $"{Select} WHERE project_key = $k ORDER BY number", ("$k", projectKey));
        var numbers = all.Select(t => t.Number).ToHashSet();
        var byParent = all.Where(t => t.ParentNumber is { } p && numbers.Contains(p)).ToLookup(t => t.ParentNumber!.Value);
        TaskNode Build(LocalTask task) => new(task, byParent[task.Number].Select(Build).ToList());
        return all.Where(t => t.ParentNumber is not { } p || !numbers.Contains(p)).Select(Build).ToList();
    }

    /// <summary>Sets the kind label ("kind:epic" and so on) and removes any other "kind:" label.</summary>
    public IReadOnlyList<string> SetKind(int number, string kind)
    {
        var name = kind?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!TaskKinds.All.Contains(name))
        {
            throw new WorkspaceException($"A task kind must be one of: {string.Join(", ", TaskKinds.All)}.");
        }

        var task = Get(number) ?? throw new WorkspaceException($"There is no task {number} in project {projectKey}.");
        var old = task.Labels.Where(l => l.StartsWith(TaskKinds.Prefix, StringComparison.OrdinalIgnoreCase)).ToList();
        return ChangeLabels(number, [TaskKinds.Prefix + name], old.Where(l => !string.Equals(l, TaskKinds.Prefix + name, StringComparison.OrdinalIgnoreCase)));
    }

    public LocalTask? Get(int number)
    {
        using var connection = workspace.Open();
        return GetCore(connection, number);
    }

    /// <summary>Accepts "12" or "#12".</summary>
    public static bool TryParseNumber(string? text, out int number) =>
        int.TryParse(text?.TrimStart('#'), NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0;

    /// <summary>Stores when the tasks of the project were last read from its tracker (projects.last_synced_at).</summary>
    public void MarkTrackerRead(DateTimeOffset at)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "UPDATE projects SET last_synced_at = $t WHERE key = $k", ("$t", Db.Stamp(at)), ("$k", projectKey));
    }

    /// <summary>When the tasks of the project were last read from its tracker; null before the first successful read.</summary>
    public DateTimeOffset? LastSyncedAt()
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => Db.ParseStampOrNull(r, 0), "SELECT last_synced_at FROM projects WHERE key = $k", ("$k", projectKey)).FirstOrDefault();
    }

    /// <summary>Stores when the GitHub issues were last read and what that did (projects.last_intake_at, last_intake_note).</summary>
    public void MarkIntake(DateTimeOffset at, string note)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "UPDATE projects SET last_intake_at = $t, last_intake_note = $n WHERE key = $k", ("$t", Db.Stamp(at)), ("$n", note), ("$k", projectKey));
    }

    /// <summary>The last GitHub issue check: when and what it did; null before the first one.</summary>
    public (DateTimeOffset At, string Note)? LastIntake()
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => Db.ParseStampOrNull(r, 0) is { } at ? ((DateTimeOffset, string)?)(at, Db.StringOrNull(r, 1) ?? string.Empty) : null,
            "SELECT last_intake_at, last_intake_note FROM projects WHERE key = $k", ("$k", projectKey)).FirstOrDefault();
    }

    /// <summary>How many tasks carry an external id that starts with <paramref name="prefix"/> (for example "github:owner/repo#").</summary>
    public int CountByExternalPrefix(string prefix)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => r.GetInt32(0),
            "SELECT COUNT(*) FROM tasks WHERE project_key = $k AND external_id IS NOT NULL AND substr(external_id, 1, length($p)) = $p", ("$k", projectKey), ("$p", prefix)).FirstOrDefault();
    }

    /// <summary>
    /// Closes the open copies of tracker items whose external id is not in <paramref name="listed"/>: the tracker's
    /// query no longer returns them. Only for a tracker project, where every task with an external id is such a
    /// copy. The pool and the parked list are not touched: an item that left the query can still be open in the tracker (moved to
    /// another iteration). A pool run drops the records of an item that is closed or missing there.
    /// Returns how many copies were closed.
    /// </summary>
    public int CloseTrackerCopiesExcept(IReadOnlySet<string> listed)
    {
        ArgumentNullException.ThrowIfNull(listed);
        using var connection = workspace.Open();
        using var transaction = connection.BeginTransaction();
        var gone = Db.Query(connection, ReadTask, $"{Select} WHERE project_key = $k AND external_id IS NOT NULL AND state = $s", ("$k", projectKey), ("$s", OpenState))
            .Where(t => !listed.Contains(t.ExternalId!)).ToList();
        var now = TimeProvider.System.GetUtcNow();
        foreach (var task in gone)
        {
            Db.Execute(connection, "UPDATE tasks SET state = $s, closed_at = $c, updated_at = $c WHERE project_key = $k AND number = $n",
                ("$s", ClosedState), ("$c", Db.Stamp(now)), ("$k", projectKey), ("$n", task.Number));
            AddHistory(connection, task.Number, HistoryKind.Closed, $"Closed: the tracker's query no longer returns {task.ExternalId}.", null, now, synced: true);
        }

        transaction.Commit();
        foreach (var task in gone)
        {
            RecordClosed(task.Number, Autopilot.Core.Sync.TaskEventNames.CloseReasons.ByPerson);
        }

        return gone.Count;
    }

    /// <summary>Keeps the iteration of the tracker items (id to iteration path); an item without one loses its row.</summary>
    public void SetIterations(IEnumerable<(string ExternalId, string? Iteration)> items)
    {
        using var connection = workspace.Open();
        using var transaction = connection.BeginTransaction();
        foreach (var (id, iteration) in items)
        {
            if (string.IsNullOrWhiteSpace(iteration))
            {
                Db.Execute(connection, "DELETE FROM tracker_iterations WHERE project_key = $k AND external_id = $e", ("$k", projectKey), ("$e", id));
                continue;
            }

            Db.Execute(connection, "INSERT INTO tracker_iterations (project_key, external_id, iteration) VALUES ($k, $e, $i) ON CONFLICT (project_key, external_id) DO UPDATE SET iteration = excluded.iteration",
                ("$k", projectKey), ("$e", id), ("$i", iteration.Trim()));
        }

        transaction.Commit();
    }

    /// <summary>The kept iteration of each tracker item (id to iteration path).</summary>
    public IReadOnlyDictionary<string, string> Iterations()
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => (Id: r.GetString(0), Iteration: r.GetString(1)), "SELECT external_id, iteration FROM tracker_iterations WHERE project_key = $k", ("$k", projectKey))
            .ToDictionary(x => x.Id, x => x.Iteration, StringComparer.Ordinal);
    }

    public LocalTask? FindByExternalId(string externalId)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, ReadTask, $"{Select} WHERE project_key = $k AND external_id = $e", ("$k", projectKey), ("$e", externalId)).FirstOrDefault();
    }

    public LocalTaskDetail? Show(int number)
    {
        using var connection = workspace.Open();
        var task = GetCore(connection, number);
        if (task is null)
        {
            return null;
        }

        var comments = Db.Query(connection,
            r => new TaskComment(r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetString(3), Db.ParseStamp(r.GetString(4)), !r.IsDBNull(5)),
            "SELECT id, task_number, author, body, created_at, synced_at FROM task_comments WHERE project_key = $k AND task_number = $n ORDER BY id",
            ("$k", projectKey), ("$n", number));
        var history = Db.Query(connection,
            r => new TaskHistoryEntry(r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetString(3), Db.StringOrNull(r, 4), Db.ParseStamp(r.GetString(5)), !r.IsDBNull(6)),
            "SELECT id, task_number, kind, summary, detail, created_at, synced_at FROM task_history WHERE project_key = $k AND task_number = $n ORDER BY id",
            ("$k", projectKey), ("$n", number));
        return new LocalTaskDetail(task, comments, history);
    }

    public TaskComment Comment(int number, string text, string? author = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new WorkspaceException("A comment cannot be empty.");
        }

        using var connection = workspace.Open();
        RequireTask(connection, number);
        var now = TimeProvider.System.GetUtcNow();
        var who = author ?? DefaultAuthor();
        using var command = Db.Command(connection,
            "INSERT INTO task_comments (project_key, task_number, author, body, created_at) VALUES ($k, $n, $a, $b, $t); SELECT last_insert_rowid()",
            ("$k", projectKey), ("$n", number), ("$a", who), ("$b", text.Trim()), ("$t", Db.Stamp(now)));
        var id = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        Db.Execute(connection, "UPDATE tasks SET updated_at = $t WHERE project_key = $k AND number = $n", ("$t", Db.Stamp(now)), ("$k", projectKey), ("$n", number));
        return new TaskComment(id, number, who, text.Trim(), now, false);
    }

    /// <summary>Closes a task. Returns false when it was already closed.</summary>
    public bool Close(int number, string? author = null) => SetState(number, true, author, null);

    /// <summary>Closes a task and says why in the <c>closed</c> event (<see cref="Autopilot.Core.Sync.TaskEventNames.CloseReasons"/>). Returns false when it was already closed.</summary>
    public bool Close(int number, string? author, string reason) => SetState(number, true, author, reason);

    /// <summary>Reopens a task. Returns false when it was already open.</summary>
    public bool Reopen(int number, string? author = null) => SetState(number, false, author, null);

    /// <summary>Adds and removes labels (case-insensitive). Returns the labels after the change.</summary>
    public IReadOnlyList<string> ChangeLabels(int number, IEnumerable<string>? add, IEnumerable<string>? remove)
    {
        using var connection = workspace.Open();
        using var transaction = Autopilot.Core.Workspace.Workspace.BeginWrite(connection);
        var task = RequireTask(connection, number);
        var labelsAt = TimeProvider.System.GetUtcNow();
        var labels = task.Labels.ToList();
        var removed = NormalizeLabels(remove);
        labels.RemoveAll(l => removed.Contains(l, StringComparer.OrdinalIgnoreCase));
        foreach (var label in NormalizeLabels(add))
        {
            if (!labels.Contains(label, StringComparer.OrdinalIgnoreCase))
            {
                labels.Add(label);
            }
        }

        if (!labels.SequenceEqual(task.Labels, StringComparer.Ordinal))
        {
            var now = TimeProvider.System.GetUtcNow();
            Db.Execute(connection, "UPDATE tasks SET labels_json = $l, updated_at = $t WHERE project_key = $k AND number = $n",
                ("$l", JsonSerializer.Serialize(labels)), ("$t", Db.Stamp(now)), ("$k", projectKey), ("$n", number));
            AddHistory(connection, number, HistoryKind.Labels, "Labels: " + (labels.Count == 0 ? "(none)" : string.Join(", ", labels)), null, now);
        }

        transaction.Commit();
        // ADR 0270: urgent added to a task that waits moves it to the front once; removing it moves nothing.
        if (labels.Contains(PoolService.UrgentLabel, StringComparer.OrdinalIgnoreCase) && !task.Labels.Contains(PoolService.UrgentLabel, StringComparer.OrdinalIgnoreCase))
        {
            new PoolService(workspace, projectKey).PrioritiseUrgent(number.ToString(CultureInfo.InvariantCulture));
        }

        foreach (var label in labels.Where(l => !task.Labels.Contains(l, StringComparer.OrdinalIgnoreCase)))
        {
            Events.Record(Autopilot.Core.Sync.TaskEventNames.Labelled, number, label.ToLowerInvariant() + "@" + Db.Stamp(labelsAt), e => e with { Label = label });
        }

        return labels;
    }

    /// <summary>Appends an agent result or other event to a task's history.</summary>
    public void AppendHistory(int number, string kind, string summary, string? detail = null)
    {
        using var connection = workspace.Open();
        RequireTask(connection, number);
        AddHistory(connection, number, kind, summary, detail, TimeProvider.System.GetUtcNow());
    }

    /// <summary>Creates the task for an external id, or updates it when title, body, labels, link or state differ.</summary>
    public (LocalTask Task, ImportOutcome Outcome) Import(TaskImport item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var title = RequireTitle(item.Title);
        var labels = NormalizeLabels(item.Labels);
        var existing = FindByExternalId(item.ExternalId);
        if (existing is not null)
        {
            // ADR 0166: a depends-on label a person put on the copy is the pool's own; the tracker does not know it, so a sync keeps it.
            var kept = existing.Labels.Where(l => l.StartsWith(DependencyLabelPrefix, StringComparison.OrdinalIgnoreCase)
                && !labels.Contains(l, StringComparer.OrdinalIgnoreCase)).ToList();
            labels = [.. labels, .. kept];
        }

        if (existing is null)
        {
            var created = Create(title, item.Body, labels, "import", item.ExternalId, item.Url, item.Closed, HistoryKind.Imported, $"Imported from {item.ExternalId}.", fixedNumber: item.Number);
            // Only the GitHub intake is grouped on create; a tracker's items get their groups from the tracker.
            return (item.ExternalId.StartsWith("github:", StringComparison.Ordinal) ? AutoGroup(created) : created, ImportOutcome.Created);
        }

        var same = existing.Title == title && existing.Body == item.Body && existing.Closed == item.Closed && existing.ExternalUrl == item.Url
            && existing.Labels.Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(labels.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        if (same)
        {
            return (existing, ImportOutcome.Unchanged);
        }

        using var connection = workspace.Open();
        using var transaction = Autopilot.Core.Workspace.Workspace.BeginWrite(connection);
        var now = TimeProvider.System.GetUtcNow();
        Db.Execute(connection,
            "UPDATE tasks SET title = $t, body = $b, labels_json = $l, state = $s, external_url = $u, updated_at = $now, closed_at = $c WHERE project_key = $k AND number = $n",
            ("$t", title), ("$b", item.Body), ("$l", JsonSerializer.Serialize(labels)), ("$s", item.Closed ? ClosedState : OpenState), ("$u", item.Url),
            ("$now", Db.Stamp(now)), ("$c", item.Closed ? Db.Stamp(existing.ClosedAt ?? now) : null), ("$k", projectKey), ("$n", existing.Number));
        AddHistory(connection, existing.Number, HistoryKind.Updated, $"Updated from {item.ExternalId}.", null, now, synced: true);
        // A group made here closes with its last task, as it does on a close. A tracker's own item keeps the tracker's state.
        int? closedParent = null;
        if (item.Closed)
        {
            LeavePool(connection, existing.Number, now);
            if (!existing.Closed && existing.ParentNumber is { } parentNumber && GetCore(connection, parentNumber)?.ExternalId is null
                && CloseParentWhenDone(connection, parentNumber, existing.Number, now))
            {
                closedParent = parentNumber;
            }
        }

        transaction.Commit();
        if (item.Closed)
        {
            LeaveParkedList(existing.Number);
            if (!existing.Closed)
            {
                RecordClosed(existing.Number, Autopilot.Core.Sync.TaskEventNames.CloseReasons.ByPerson);
            }

            if (closedParent is { } parent)
            {
                LeaveParkedList(parent);
                RecordClosed(parent, Autopilot.Core.Sync.TaskEventNames.CloseReasons.ByPerson);
            }
        }

        return (Get(existing.Number)!, ImportOutcome.Updated);
    }

    private const string DependencyLabelPrefix = "depends-on:";

    private static readonly System.Text.RegularExpressions.Regex ExternalPattern =
        new("^[a-z0-9][a-z0-9-]*:.+$", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    /// <summary>Checks that an external id is "system:id" (lowercase slug, non-empty id) and throws otherwise.</summary>
    public static string RequireExternalId(string? externalId)
    {
        var value = externalId?.Trim() ?? string.Empty;
        if (!ExternalPattern.IsMatch(value) || value[(value.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim().Length == 0)
        {
            throw new WorkspaceException($"\"{externalId}\" is not a valid external id. Use <system>:<id>, such as jira:ABC-12 (system: lowercase letters, digits and dashes).");
        }

        return value;
    }

    /// <summary>
    /// Creates the task with this external id, or updates the one that has it. A null body, labels or state keeps
    /// what the task has (an open task on create). The same call twice changes nothing and adds no history.
    /// </summary>
    public (LocalTask Task, ImportOutcome Outcome) Upsert(string externalId, string title, string? body = null, IEnumerable<string>? labels = null, bool? closed = null)
    {
        var external = RequireExternalId(externalId);
        RequireTitle(title);
        var existing = FindByExternalId(external);
        return Import(new TaskImport(
            external,
            title,
            body ?? existing?.Body ?? string.Empty,
            labels is null ? existing?.Labels ?? [] : NormalizeLabels(labels),
            closed ?? existing?.Closed ?? false,
            existing?.ExternalUrl));
    }

    /// <summary>Comments and history entries not yet sent to the tracker.</summary>
    public (IReadOnlyList<TaskComment> Comments, IReadOnlyList<TaskHistoryEntry> History) Unsynced(int number)
    {
        var detail = Show(number) ?? throw new WorkspaceException($"There is no task {number} in project {projectKey}.");
        return (detail.Comments.Where(c => !c.Synced).ToList(), detail.History.Where(h => !h.Synced).ToList());
    }

    public void MarkSynced(IEnumerable<long> commentIds, IEnumerable<long> historyIds)
    {
        using var connection = workspace.Open();
        using var transaction = Autopilot.Core.Workspace.Workspace.BeginWrite(connection);
        var now = Db.Stamp(TimeProvider.System.GetUtcNow());
        foreach (var id in commentIds)
        {
            Db.Execute(connection, "UPDATE task_comments SET synced_at = $t WHERE id = $i AND project_key = $k", ("$t", now), ("$i", id), ("$k", projectKey));
        }

        foreach (var id in historyIds)
        {
            Db.Execute(connection, "UPDATE task_history SET synced_at = $t WHERE id = $i AND project_key = $k", ("$t", now), ("$i", id), ("$k", projectKey));
        }

        transaction.Commit();
    }

    public static string DefaultAuthor() =>
        string.IsNullOrWhiteSpace(Environment.UserName) ? "unknown" : Environment.UserName;

    // ---------- internals ----------

    private const string Select =
        "SELECT number, title, body, state, labels_json, external_id, external_url, author, created_at, updated_at, closed_at, parent_number FROM tasks";

    private static LocalTask ReadTask(SqliteDataReader r) => new(
        r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3) == ClosedState,
        JsonSerializer.Deserialize<List<string>>(r.GetString(4)) ?? [],
        Db.StringOrNull(r, 5), Db.StringOrNull(r, 6), r.GetString(7),
        Db.ParseStamp(r.GetString(8)), Db.ParseStamp(r.GetString(9)), Db.ParseStampOrNull(r, 10), r.IsDBNull(11) ? null : r.GetInt32(11));

    private LocalTask? GetCore(SqliteConnection connection, int number) =>
        Db.Query(connection, ReadTask, $"{Select} WHERE project_key = $k AND number = $n", ("$k", projectKey), ("$n", number)).FirstOrDefault();

    private LocalTask RequireTask(SqliteConnection connection, int number) =>
        GetCore(connection, number) ?? throw new WorkspaceException($"There is no task {number} in project {projectKey}.");

    private LocalTask Create(string title, string body, List<string> labels, string author, string? externalId, string? url, bool closed, string kind, string summary, int? parentNumber = null, int? fixedNumber = null)
    {
        using var connection = workspace.Open();
        using var transaction = Autopilot.Core.Workspace.Workspace.BeginWrite(connection);
        using var max = Db.Command(connection, "SELECT COALESCE(MAX(number), 0) + 1 FROM tasks WHERE project_key = $k", ("$k", projectKey));
        var number = Convert.ToInt32(max.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (fixedNumber is { } wanted)
        {
            // A number the source gave (ADR 0261) is the task's public number; a taken one is never reused.
            if (GetCore(connection, wanted) is not null)
            {
                throw new WorkspaceException($"Task number {wanted} is already used in project {projectKey}.");
            }

            number = wanted;
        }

        var now = TimeProvider.System.GetUtcNow();
        Db.Execute(connection,
            "INSERT INTO tasks (project_key, number, title, body, state, labels_json, external_id, external_url, author, created_at, updated_at, closed_at, parent_number) "
            + "VALUES ($k, $n, $t, $b, $s, $l, $e, $u, $a, $now, $now, $c, $p)",
            ("$k", projectKey), ("$n", number), ("$t", title), ("$b", body), ("$s", closed ? ClosedState : OpenState), ("$l", JsonSerializer.Serialize(labels)),
            ("$e", externalId), ("$u", url), ("$a", author), ("$now", Db.Stamp(now)), ("$c", closed ? Db.Stamp(now) : null), ("$p", parentNumber));
        AddHistory(connection, number, kind, summary, null, now, synced: externalId is not null);
        if (labels.Contains("bug", StringComparer.OrdinalIgnoreCase))
        {
            // A bug task that names a task merged in the last 14 days is a regression link for that task.
            new Autopilot.Core.Runs.RegressionStore(workspace, projectKey).RecordBugTaskIn(connection, number, title, body, now);
        }

        transaction.Commit();
        if (summary != GroupCreatedSummary && kind is HistoryKind.Created or HistoryKind.Imported)
        {
            Events.Record(Autopilot.Core.Sync.TaskEventNames.Imported, number, externalId);
        }

        return GetCore(connection, number)!;
    }

    private void RecordClosed(int number, string reason) =>
        Events.Record(Autopilot.Core.Sync.TaskEventNames.Closed, number, reason, e => e with { Reason = reason });

    private List<LocalTask> ChildrenCore(SqliteConnection connection, int parentNumber) =>
        Db.Query(connection, ReadTask, $"{Select} WHERE project_key = $k AND parent_number = $p ORDER BY number", ("$k", projectKey), ("$p", parentNumber));

    /// <summary>Closes the parent when the child that was just closed was the last open one.</summary>
    private bool CloseParentWhenDone(SqliteConnection connection, int parentNumber, int closedChild, DateTimeOffset now)
    {
        var parent = GetCore(connection, parentNumber);
        if (parent is null || parent.Closed || ChildrenCore(connection, parentNumber).Any(c => !c.Closed && c.Number != closedChild))
        {
            return false;
        }

        Db.Execute(connection, "UPDATE tasks SET state = $s, closed_at = $t, updated_at = $t WHERE project_key = $k AND number = $n",
            ("$s", ClosedState), ("$t", Db.Stamp(now)), ("$k", projectKey), ("$n", parentNumber));
        AddHistory(connection, parentNumber, HistoryKind.Closed, "Closed automatically: all child tasks are closed.", null, now);
        LeavePool(connection, parentNumber, now);
        return true;
    }

    /// <summary>A closed task leaves the pool queue in the same step; the history says so.</summary>
    private void LeavePool(SqliteConnection connection, int number, DateTimeOffset now)
    {
        var pool = new PoolService(workspace, projectKey);
        if (PoolIdsOf(connection, number).Count(id => pool.RemoveIn(connection, id)) > 0)
        {
            AddHistory(connection, number, HistoryKind.Pool, "Removed from the pool: closed.", null, now);
        }
    }

    /// <summary>
    /// The ids the pool can know a task by. The copy of a tracker item runs under the tracker id, and its own number is left out when
    /// it is the tracker id of another copy. Every other task has only its number.
    /// </summary>
    private List<string> PoolIdsOf(SqliteConnection connection, int number)
    {
        var own = number.ToString(CultureInfo.InvariantCulture);
        if (GetCore(connection, number)?.ExternalId is not { Length: > 0 } external
            || (new ProjectRegistry(workspace).Get(projectKey)?.TaskSource ?? ProjectRegistry.LocalSource) == ProjectRegistry.LocalSource)
        {
            return [own];
        }

        var ofOther = own != external && Db.Query(connection, r => r.GetInt32(0), "SELECT number FROM tasks WHERE project_key = $k AND external_id = $e",
            ("$k", projectKey), ("$e", own)).Count > 0;
        return own == external || ofOther ? [external] : [external, own];
    }

    private bool SetState(int number, bool close, string? author, string? reason)
    {
        using var connection = workspace.Open();
        using var transaction = Autopilot.Core.Workspace.Workspace.BeginWrite(connection);
        var task = RequireTask(connection, number);
        if (close)
        {
            Autopilot.Core.Intake.SourceClaimStore.ClosedByPerson(workspace, projectKey, number, task.ExternalId, reason);
        }

        if (task.Closed == close)
        {
            return false;
        }

        var now = TimeProvider.System.GetUtcNow();
        Db.Execute(connection, "UPDATE tasks SET state = $s, closed_at = $c, updated_at = $t WHERE project_key = $k AND number = $n",
            ("$s", close ? ClosedState : OpenState), ("$c", close ? Db.Stamp(now) : null), ("$t", Db.Stamp(now)), ("$k", projectKey), ("$n", number));
        AddHistory(connection, number, close ? HistoryKind.Closed : HistoryKind.Reopened, (close ? "Closed" : "Reopened") + $" by {author ?? DefaultAuthor()}.", null, now);
        if (!close)
        {
            // A task merged in the last 14 days that is reopened is a regression link.
            new Autopilot.Core.Runs.RegressionStore(workspace, projectKey).RecordReopenedIn(connection, number.ToString(CultureInfo.InvariantCulture), now);
        }

        int? closedParent = null;
        if (close && task.ParentNumber is { } parentNumber && CloseParentWhenDone(connection, parentNumber, number, now))
        {
            closedParent = parentNumber;
        }

        if (close)
        {
            LeavePool(connection, number, now);
        }

        transaction.Commit();
        if (close)
        {
            LeaveParkedList(number);
            RecordClosed(number, reason ?? Autopilot.Core.Sync.TaskEventNames.CloseReasons.ByPerson);
            if (closedParent is { } parent)
            {
                LeaveParkedList(parent);
                RecordClosed(parent, Autopilot.Core.Sync.TaskEventNames.CloseReasons.ByPerson);
            }
        }

        return true;
    }

    /// <summary>
    /// A closed task leaves the parked list too, with what the re-check remembers about it, so a task that depends on it
    /// does not see a parked dependency. A running task is not touched here: its slot belongs to the run.
    /// </summary>
    private void LeaveParkedList(int number)
    {
        List<string> ids;
        using (var connection = workspace.Open())
        {
            ids = PoolIdsOf(connection, number);
        }

        var state = new PoolStateStore(workspace, projectKey);
        if (ids.Count(state.Unpark) > 0)
        {
            AppendHistory(number, HistoryKind.Pool, "Removed from the parked list: closed.");
        }
    }

    private void AddHistory(SqliteConnection connection, int number, string kind, string summary, string? detail, DateTimeOffset now, bool synced = false) =>
        Db.Execute(connection,
            "INSERT INTO task_history (project_key, task_number, kind, summary, detail, created_at, synced_at) VALUES ($k, $n, $kind, $s, $d, $t, $sync)",
            ("$k", projectKey), ("$n", number), ("$kind", kind), ("$s", summary), ("$d", detail), ("$t", Db.Stamp(now)), ("$sync", synced ? Db.Stamp(now) : null));

    private static string RequireTitle(string? title)
    {
        var text = title?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            throw new WorkspaceException("A task needs a title.");
        }

        return text.Length > MaxTitleLength ? throw new WorkspaceException($"A title can have at most {MaxTitleLength} characters.") : text;
    }

    private static List<string> NormalizeLabels(IEnumerable<string>? labels)
    {
        var result = new List<string>();
        foreach (var label in (labels ?? []).SelectMany(l => l.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            if (!result.Contains(label, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(label);
            }
        }

        return result;
    }
}
