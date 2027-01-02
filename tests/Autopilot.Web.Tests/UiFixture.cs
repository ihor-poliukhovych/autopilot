using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Jobs;
using Autopilot.Core.Local;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Autopilot.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;

namespace Autopilot.Web.Tests;

/// <summary>
/// Every test host would watch its appsettings files (one inotify instance each). Switched off before any host is built, so many
/// hosts in one run cannot use up the per-user limit.
/// </summary>
internal static class NoConfigWatching
{
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Init() => Environment.SetEnvironmentVariable("DOTNET_hostBuilder__reloadConfigOnChange", "false");
}

public sealed class FakeChecker : ISetupChecker
{
    public List<SetupCheckRequest> Requests { get; } = [];

    /// <summary>Lines returned for every request; tests replace it to make a check fail.</summary>
    public Func<SetupCheckRequest, IReadOnlyList<CheckLine>> Lines { get; set; } = request =>
    [
        new CheckLine(CheckLine.Ok, "dotnet", "10.0"),
        new CheckLine(CheckLine.Ok, "git", "2.50"),
        new CheckLine(CheckLine.Ok, "claude", "2.0"),
        new CheckLine(CheckLine.Ok, "git repository", request.RepositoryFolder),
        new CheckLine(CheckLine.Ok, "base branch", "main (abc123)"),
        new CheckLine(CheckLine.Ok, "config", "ok"),
        new CheckLine(CheckLine.Ok, "writable paths", "src/**"),
        new CheckLine(request.SkipBuild ? CheckLine.Skip : CheckLine.Ok, "build command", "dotnet build"),
        new CheckLine(request.SkipBuild ? CheckLine.Skip : CheckLine.Ok, "test command", "dotnet test"),
        new CheckLine(CheckLine.Ok, "work items", "local"),
    ];

    public Task<IReadOnlyList<CheckLine>> RunAsync(SetupCheckRequest request, CancellationToken ct)
    {
        Requests.Add(request);
        return Task.FromResult(Lines(request));
    }

    public Task<AutopilotConfig> DetectDefaultsAsync(string repositoryFolder, string? baseBranch, CancellationToken ct) =>
        Task.FromResult(new AutopilotConfig { BaseBranch = baseBranch ?? "main", Commands = new CommandsConfig { Build = "make", Test = "make test" } });
}

public sealed class FakeSources : IWorkItemSourceFactory
{
    public IWorkItemSource Create(string repositoryFolder, AutopilotConfig config, string dataFolder, LocalTaskService? tasks) =>
        tasks is null
            ? new LocalWorkItemSource(repositoryFolder, dataFolder)
            : new LocalTaskWorkItemSource(tasks, new TriageStore(repositoryFolder, dataFolder));
}

public sealed class FakeAdo : IAzureDevOpsProbe
{
    public ModuleConfig? Seen { get; private set; }

    public int SeenSkip { get; private set; }

    public bool? SeenDryRun { get; private set; }

    public string? SeenIteration { get; private set; }

    public Task<TrackerImportReport> ImportAsync(ModuleConfig module, string repositoryFolder, LocalTaskService tasks, int? limit, bool dryRun, string? iteration, CancellationToken ct)
    {
        Seen = module;
        SeenDryRun = dryRun;
        SeenIteration = iteration;
        return Task.FromResult(new TrackerImportReport(3, 1, 2, dryRun));
    }

    public Task<AdoAccount> AccountAsync(ModuleConfig module, string repositoryFolder, CancellationToken ct)
    {
        Seen = module;
        return Task.FromResult(new AdoAccount("Ada Agent", "ada@contoso.com", "autopilot-shop", "tag query", "assigned query"));
    }

    public Task<WorkItemPreviewPage> PreviewAsync(ModuleConfig module, string repositoryFolder, int skip, int take, CancellationToken ct)
    {
        Seen = module;
        SeenSkip = skip;
        return Task.FromResult(new WorkItemPreviewPage([new WorkItemPreview("101", "Fix the login page", "Bug", "Active", null, null)], 11, skip, take, HasMore: true, Truncated: false));
    }
}

public sealed class FakeLauncher : IJobLauncher
{
    public List<(string File, string[] Arguments, string Folder)> Launched { get; } = [];

    public int NextPid { get; set; } = 4242;

    /// <summary>Thrown by the next launches when set, to test a process that cannot start.</summary>
    public Exception? Failure { get; set; }

    public int Launch(string fileName, IReadOnlyList<string> arguments, string workingDirectory)
    {
        if (Failure is not null)
        {
            throw Failure;
        }

        Launched.Add((fileName, [.. arguments], workingDirectory));
        return NextPid++;
    }
}

public sealed class FakeClaudeAccount : IClaudeAccount
{
    public ClaudeAccountView Status { get; set; } = new(true, "first@example.com", "max", "max_5x", null);

    public ClaudeLoginStart Login { get; set; } = new(true, "claude auth login", null);

    public int LoginCalls { get; private set; }

    /// <summary>The config folder of each login that was started, in order (null: the folder of this process).</summary>
    public List<string?> LoginFolders { get; } = [];

    /// <summary>What a status check of one sign-in folder answers; a folder not in the map gets <see cref="Status"/>.</summary>
    public Dictionary<string, ClaudeAccountView> FolderStatus { get; } = [];

    public Task<ClaudeAccountView> StatusAsync(CancellationToken ct, string? configFolder = null) =>
        Task.FromResult(configFolder is not null && FolderStatus.TryGetValue(configFolder, out var own) ? own : Status);

    public ClaudeLoginStart StartLogin(string? configFolder = null)
    {
        LoginCalls++;
        LoginFolders.Add(configFolder);
        return Login;
    }
}

public sealed class FakeKiller : IProcessKiller
{
    public List<int> Killed { get; } = [];

    public void Kill(int pid) => Killed.Add(pid);
}

public sealed class FakeScheduler : IScheduler
{
    public Dictionary<string, ScheduledJob> Jobs { get; } = [];

    public string Description => "a test scheduler";

    public Task InstallAsync(ScheduledJob job, CancellationToken ct)
    {
        Jobs[job.Name] = job;
        return Task.CompletedTask;
    }

    /// <summary>When set, reading and removing fail with this message, as an unreadable crontab does.</summary>
    public string? Fails { get; set; }

    public Task<bool> RemoveAsync(string name, CancellationToken ct) =>
        Fails is null ? Task.FromResult(Jobs.Remove(name)) : throw new Autopilot.Core.Workspace.WorkspaceException(Fails);

    public Task<bool> ExistsAsync(string name, CancellationToken ct) =>
        Fails is null ? Task.FromResult(Jobs.ContainsKey(name)) : throw new Autopilot.Core.Workspace.WorkspaceException(Fails);
}

/// <summary>An in-memory host over a temp workspace. No key by default, like the real UI on this computer; with a key the client is already signed in.</summary>
public sealed class UiFixture : IAsyncDisposable
{
    public const string Key = "test-key";

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-ui-" + Guid.NewGuid().ToString("N"));
    private readonly WebApplication _app;

    public UiFixture(bool signedIn = true, bool withAdo = true, bool? requireKey = false, TimeSpan? cacheTtl = null, Workspace? workspace = null, System.Net.IPAddress? bind = null, IWorkItemSourceFactory? sources = null, Action<string>? requestLog = null, bool withClaudeAccount = true, Autopilot.Core.Updates.UpdateOptions? updates = null, Autopilot.Core.Intake.IGitHubIssueReader? issues = null, TimeProvider? clock = null, string? claudeTasksFolder = null, Autopilot.Core.Knowledge.IKbPullRequests? kbPullRequests = null, Func<Autopilot.Core.Workspace.ProjectRecord, Autopilot.Core.Knowledge.KbAsk?>? kbAsk = null, Autopilot.Core.Git.IRemoteBranchReader? remoteBranches = null)
    {
        Directory.CreateDirectory(_temp);
        RepoFolder = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(Path.Combine(RepoFolder, ".git")); // the registry only needs the entry to exist
        Workspace = workspace ?? new Workspace(Path.Combine(_temp, "ws"));
        Options = new WebUiOptions
        {
            Workspace = Workspace,
            Checker = Checker,
            Sources = sources ?? new FakeSources(),
            AzureDevOps = withAdo ? Ado : null,
            ClaudeAccount = withClaudeAccount ? ClaudeAccount : null,
            BaseCommit = (_, _, _) => Task.FromResult(BaseCommit),
            Program = new ProgramInfo("autopilot", []),
            Launcher = Launcher,
            Killer = Killer,
            Scheduler = Scheduler,
            IsProcessAlive = pid => AliveProcesses.Contains(pid),
            ProcessStartedAt = pid => ProcessStarts.TryGetValue(pid, out var at) ? at : null,
            Environment = name => name == "AUTOPILOT_ADO_PAT" ? "x" : null,
            SessionKey = Key,
            RequireKey = requireKey,
            BindAddress = bind ?? System.Net.IPAddress.Loopback,
            TrackerCacheTtl = cacheTtl ?? TimeSpan.FromSeconds(30),
            RequestLog = requestLog,
            Updates = updates,
            IssueReader = issues,
            RemoteBranches = remoteBranches,
            Clock = clock ?? TimeProvider.System,
            ClaudeTasksFolder = claudeTasksFolder ?? Path.Combine(_temp, "claude-tasks"),
            KbPullRequests = kbPullRequests is null ? null : (_, _, _) => Task.FromResult<Autopilot.Core.Knowledge.IKbPullRequests?>(kbPullRequests),
            KbAsk = kbAsk,
        };
        _app = WebUi.Build(Options, builder => builder.WebHost.UseTestServer());
        _app.StartAsync().GetAwaiter().GetResult();
        Server = _app.GetTestServer();
        Client = Server.CreateClient();
        if (signedIn && requireKey == true)
        {
            SignIn(Client);
        }
    }

    public string RepoFolder { get; }

    /// <summary>The head commit of the base branch the setup service sees. Null (the default) means unknown, so nothing is reused.</summary>
    public string? BaseCommit { get; set; }

    public Workspace Workspace { get; }

    public WebUiOptions Options { get; }

    public FakeChecker Checker { get; } = new();

    public FakeAdo Ado { get; } = new();

    public FakeClaudeAccount ClaudeAccount { get; } = new();

    public FakeLauncher Launcher { get; } = new();

    public FakeKiller Killer { get; } = new();

    public FakeScheduler Scheduler { get; } = new();

    public HashSet<int> AliveProcesses { get; } = [];

    /// <summary>When a fake process of <see cref="AliveProcesses"/> started; unknown when not listed.</summary>
    public Dictionary<int, DateTimeOffset> ProcessStarts { get; } = [];

    public TestServer Server { get; }

    public HttpClient Client { get; }

    public static void SignIn(HttpClient client)
    {
        var response = client.GetAsync($"/?key={Key}").GetAwaiter().GetResult();
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var cookie = response.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        client.DefaultRequestHeaders.Add("Cookie", cookie);
    }

    /// <summary>A request the way the page makes it: custom header and a matching Origin.</summary>
    public HttpRequestMessage Request(HttpMethod method, string path, object? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add(SessionGuard.RequestHeader, "1");
        request.Headers.Add("Origin", "http://localhost");
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return request;
    }

    public async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpMethod method, string path, object? body = null)
    {
        using var response = await Client.SendAsync(Request(method, path, body));
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    public Task<(HttpStatusCode Status, JsonElement Body)> GetAsync(string path) => SendAsync(HttpMethod.Get, path);

    public Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(string path, object? body = null) => SendAsync(HttpMethod.Post, path, body ?? new { });

    /// <summary>A valid draft pointing at the temp repository folder.</summary>
    public object Draft(string key = "demo", string taskSource = "local", object? ado = null) => new
    {
        key,
        displayName = "Demo",
        repositoryFolder = RepoFolder,
        baseBranch = "main",
        buildCommand = "make",
        testCommand = "make test",
        writablePaths = new[] { "src/**" },
        riskPaths = new[] { "**/*.csproj" },
        taskSource,
        ado = ado ?? new { },
    };

    /// <summary>
    /// Adds a project. <c>tasks.autoGroup</c> is off unless asked for, so a test places its own tasks in the tree; the
    /// product default is on, and the tests of that rule pass true.
    /// </summary>
    public async Task<JsonElement> CreateProjectAsync(string key = "demo", bool autoGroup = false)
    {
        var (status, body) = await PostAsync("/api/projects", Draft(key));
        Assert.True(status == HttpStatusCode.Created, body.ToString());
        var data = Workspace.ProjectFolder(key);
        ConfigLoader.Save(ConfigLoader.Load(RepoFolder, data) with { Tasks = new TasksConfig { AutoGroup = autoGroup } }, RepoFolder, data);
        return body;
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.DisposeAsync();
        // A pooled connection keeps autopilot.db open, and Windows does not delete an open file.
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_temp, recursive: true);
        }
        catch (IOException)
        {
            // Windows may hold the SQLite file a moment longer; the temp folder is cleaned later.
        }
    }
}
