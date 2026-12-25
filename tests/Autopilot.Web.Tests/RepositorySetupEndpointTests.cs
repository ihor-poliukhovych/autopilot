using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Onboarding;
using Autopilot.Core.Workspace;
using Autopilot.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Autopilot.Web.Tests;

/// <summary>
/// Task 840: the free detection and the one-step setup of an existing project, over a real git history in the fixture's
/// repository folder and a fake analyst. No real agent runs here.
/// </summary>
public sealed class RepositorySetupEndpointTests
{
    private const string Detect = "/api/projects/demo/checklist/detect";
    private const string Setup = "/api/projects/demo/checklist/setup";

    private sealed class Fixture : IAsyncDisposable
    {
        private WebApplication? _app;
        private HttpClient? _client;

        public UiFixture Ui { get; } = new();

        public FakeOnboardingAnalyst Analyst { get; } = new(
            [new AnalystProposal(new KbProposal(KbProposalKind.NewEntry, OnboardingProposalKinds.CodeStyle.TargetPath, "# Code style\nUse spaces.", ["code-style-rule"]), ["src/a.cs"], ["indent"])],
            stepsUsed: 3,
            tokensUsed: 100);

        public static async Task<Fixture> CreateAsync(bool history = true)
        {
            var f = new Fixture();
            await f.Ui.CreateProjectAsync();
            if (history)
            {
                Directory.Delete(Path.Combine(f.Ui.RepoFolder, ".git"), recursive: true);
                Git(f.Ui.RepoFolder, "init", "-q", "-b", "main");
                foreach (var subject in new[] { "feat(ui): one", "fix(core): two", "feat: three", "docs: four", "chore(ci): five" })
                {
                    Git(f.Ui.RepoFolder, "-c", "user.name=t", "-c", "user.email=t@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "--allow-empty", "-m", subject);
                }
            }

            // Adding the project already ran the auto setup (ADR 0105) on the repository as it was then, and it settled the
            // conventions and repository files items. These tests start from the open items, so put that setup back.
            ProjectAutoSetupRunner.Undo(new ProjectRegistry(f.Ui.Workspace), "demo");

            f._app = WebUi.Build(f.Ui.Options, b =>
            {
                b.WebHost.UseTestServer();
                b.Services.AddSingleton<IOnboardingAnalyst>(f.Analyst);
            });
            await f._app.StartAsync();
            f._client = f._app.GetTestServer().CreateClient();
            return f;
        }

        public async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpMethod method, string path, object? body = null)
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.Add(SessionGuard.RequestHeader, "1");
            request.Headers.Add("Origin", "http://localhost");
            if (body is not null) request.Content = JsonContent.Create(body);
            using var response = await _client!.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
        }

        public AutopilotConfig Config => ConfigLoader.Load(Ui.RepoFolder, Ui.Workspace.ProjectFolder("demo"));

        /// <summary>Every file of the repository folder outside .git, with its content.</summary>
        public List<string> RepositoryFiles() => [.. Directory.EnumerateFiles(Ui.RepoFolder, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(Ui.RepoFolder, p).Replace('\\', '/'))
            .Where(p => !p.StartsWith(".git/", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Select(p => p + "\n" + File.ReadAllText(Path.Combine(Ui.RepoFolder, p)))];

        private static void Git(string folder, params string[] args)
        {
            var info = new ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var arg in args) info.ArgumentList.Add(arg);
            using var process = Autopilot.Core.Process.GitExecutable.Start(info)!;
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, error);
        }

        public async ValueTask DisposeAsync()
        {
            _client?.Dispose();
            if (_app is not null) await _app.DisposeAsync();
            // Git marks its object files read-only, and Windows does not delete those.
            if (Directory.Exists(Ui.RepoFolder))
            {
                foreach (var file in Directory.EnumerateFiles(Ui.RepoFolder, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            }

            await Ui.DisposeAsync();
        }
    }

    private static JsonElement Item(JsonElement view, string id) =>
        view.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == id);

    private static string State(JsonElement view, string id) => Item(view, id).GetProperty("state").GetString()!;

    private static object Body(bool conventions = false, bool style = false, string? repoAssets = null) =>
        new { conventions, style, repoAssets, confirm = true };

    [Fact]
    public async Task A_conventional_history_shows_the_commit_template_and_Use_it_turns_the_row_done()
    {
        await using var f = await Fixture.CreateAsync();
        var files = f.RepositoryFiles();

        var (status, detection) = await f.SendAsync(HttpMethod.Get, Detect);

        Assert.Equal(HttpStatusCode.OK, status);
        var commit = detection.GetProperty("conventions").GetProperty("naming").GetProperty("commit");
        Assert.Equal("{type}: {subject}", commit.GetProperty("template").GetString());
        Assert.Equal("5 of 5 commits look like feat(scope): …", commit.GetProperty("evidence").GetString());
        Assert.Equal(3, commit.GetProperty("examples").GetArrayLength());
        Assert.Null(f.Config.CommitTemplate); // detection writes nothing

        var (_, view) = await f.SendAsync(HttpMethod.Post, Setup, Body(conventions: true));

        Assert.Equal("done", State(view, "conventions"));
        Assert.Equal("{type}: {subject}", f.Config.CommitTemplate);
        Assert.Null(f.Config.BranchTemplate); // not detected, so not written
        Assert.Null(f.Config.PrTitleTemplate);
        Assert.Equal(files, f.RepositoryFiles());
        Assert.Equal(0, f.Analyst.Calls);
    }

    [Fact]
    public async Task Setup_with_the_style_step_unticked_makes_no_agent_call()
    {
        await using var f = await Fixture.CreateAsync();

        var (status, _) = await f.SendAsync(HttpMethod.Post, Setup, Body(conventions: true, style: false));

        Assert.Equal(HttpStatusCode.OK, status);
        var (_, analysis) = await f.SendAsync(HttpMethod.Get, "/api/projects/demo/onboarding/state");
        Assert.Equal("not-started", analysis.GetProperty("state").GetString());
        Assert.Equal(0, f.Analyst.Calls);
    }

    [Fact]
    public async Task Setup_with_the_style_step_stores_a_proposal_the_row_links_to_and_leaves_the_repository_alone()
    {
        await using var f = await Fixture.CreateAsync();
        var files = f.RepositoryFiles();

        await f.SendAsync(HttpMethod.Post, Setup, Body(style: true));
        await Wait.UntilAsync(
            async () => (await f.SendAsync(HttpMethod.Get, "/api/projects/demo/onboarding/state")).Body.GetProperty("state").GetString() == "completed",
            "the analysis to finish");
        var (_, view) = await f.SendAsync(HttpMethod.Get, "/api/projects/demo/checklist");

        Assert.Equal(1, f.Analyst.Calls);
        var proposal = Assert.Single(new KbProposalStore(f.Ui.Workspace, "demo").List(KbProposalStatus.Pending));
        Assert.Equal(OnboardingProposalKinds.CodeStyle.TargetPath, proposal.TargetPath);
        var style = Item(view, "style-rule");
        Assert.Equal("open", style.GetProperty("state").GetString());
        Assert.Equal("A Code style proposal waits for your review.", style.GetProperty("detail").GetString());
        Assert.Equal("#/p/demo/knowledge", style.GetProperty("link").GetString());
        Assert.Equal(proposal.Id, style.GetProperty("proposalId").GetInt64());
        Assert.Equal(files, f.RepositoryFiles());
    }

    [Fact]
    public async Task Repository_assets_stay_off_until_a_confirmed_explicit_choice()
    {
        await using var f = await Fixture.CreateAsync();
        File.WriteAllText(Path.Combine(f.Ui.RepoFolder, "AGENTS.md"), "# rules");

        var (_, detection) = await f.SendAsync(HttpMethod.Get, Detect);
        var assets = detection.GetProperty("repoAssets");
        Assert.Equal("rules", assets.GetProperty("recommended").GetString());
        Assert.Equal("AGENTS.md", assets.GetProperty("assets").GetProperty("groups")[0].GetProperty("files")[0].GetProperty("relativePath").GetString());
        Assert.Equal(RepoAssets.None, f.Config.RepoAssets);

        var (_, untouched) = await f.SendAsync(HttpMethod.Post, Setup, Body(conventions: true, repoAssets: null));
        Assert.Equal("open", State(untouched, "repo-assets"));
        Assert.Equal(RepoAssets.None, f.Config.RepoAssets);

        var (refused, _) = await f.SendAsync(HttpMethod.Post, Setup, new { repoAssets = "rules" });
        Assert.Equal(HttpStatusCode.BadRequest, refused);
        Assert.Equal(RepoAssets.None, f.Config.RepoAssets);

        var (_, view) = await f.SendAsync(HttpMethod.Post, Setup, Body(repoAssets: "rules"));
        Assert.Equal("done", State(view, "repo-assets"));
        Assert.Equal(RepoAssets.Rules, f.Config.RepoAssets);
    }

    [Fact]
    public async Task Keep_them_off_counts_as_reviewed_and_survives_a_skip_and_restore()
    {
        await using var f = await Fixture.CreateAsync();
        File.WriteAllText(Path.Combine(f.Ui.RepoFolder, "CLAUDE.md"), "# rules");

        var (_, view) = await f.SendAsync(HttpMethod.Post, Setup, Body(repoAssets: "none"));

        Assert.Equal("done", State(view, "repo-assets"));
        Assert.Equal("Reviewed: kept off.", Item(view, "repo-assets").GetProperty("detail").GetString());
        Assert.Equal(RepoAssets.None, f.Config.RepoAssets);
        await f.SendAsync(HttpMethod.Post, "/api/projects/demo/checklist/style-rule/skip", new { });
        await f.SendAsync(HttpMethod.Post, "/api/projects/demo/checklist/style-rule/restore", new { });
        Assert.Contains("\"repoAssetsReviewed\":true", new ProjectRegistry(f.Ui.Workspace).Get("demo")!.SettingsJson, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"conventions":true,"style":true,"repoAssets":"rules","confirm":false}""")]
    public async Task Setup_without_a_confirm_returns_400_and_writes_nothing(string json)
    {
        await using var f = await Fixture.CreateAsync();

        var (status, answer) = await f.SendAsync(HttpMethod.Post, Setup, JsonDocument.Parse(json).RootElement);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("confirm", answer.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Null(f.Config.CommitTemplate);
        Assert.Equal(RepoAssets.None, f.Config.RepoAssets);
        Assert.Equal(0, f.Analyst.Calls);
    }

    [Fact]
    public async Task A_folder_git_cannot_read_gives_a_message_on_the_item_not_a_server_error()
    {
        await using var f = await Fixture.CreateAsync(history: false); // the fixture's .git folder is empty

        var (status, detection) = await f.SendAsync(HttpMethod.Get, Detect);

        Assert.Equal(HttpStatusCode.OK, status);
        var conventions = detection.GetProperty("conventions");
        Assert.StartsWith("Could not read the git history", conventions.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, conventions.GetProperty("naming").ValueKind);
        Assert.Equal(JsonValueKind.Null, detection.GetProperty("repoAssets").ValueKind); // that item is not open
    }
}
