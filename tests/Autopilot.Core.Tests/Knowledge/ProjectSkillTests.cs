using Autopilot.Core.Config;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Roles;

namespace Autopilot.Core.Tests.Knowledge;

/// <summary>The project skill: where it is stored, what is refused, and how it reaches a run.</summary>
public sealed class ProjectSkillTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("project-skill-").FullName;

    private string Data => Path.Combine(_root, "data");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void A_project_has_no_skill_until_one_is_saved()
    {
        Assert.Null(ProjectSkill.Read(_root, Data));

        var saved = ProjectSkill.Save(_root, Data, "\r\n# How we work\r\nAsk first.\r\n\r\n", version: null);

        Assert.Equal("# How we work\nAsk first.\n", saved!.Text);
        Assert.Equal(saved, ProjectSkill.Read(_root, Data));
        Assert.Equal(Path.Combine(Data, "project-skill.md"), ProjectSkill.FilePath(_root, Data));
    }

    [Fact]
    public void Without_a_workspace_folder_it_is_kept_under_dot_autopilot()
    {
        Assert.Equal(Path.Combine(_root, ".autopilot", "project-skill.md"), ProjectSkill.FilePath(_root));
    }

    [Fact]
    public void A_save_with_an_old_version_is_a_conflict_and_blank_text_removes_the_skill()
    {
        var first = ProjectSkill.Save(_root, Data, "One.", version: null)!;
        ProjectSkill.Save(_root, Data, "Two.", first.Version);

        var error = Assert.Throws<ProjectSkillException>(() => ProjectSkill.Save(_root, Data, "Three.", first.Version));
        Assert.True(error.Conflict);
        Assert.Equal("Two.\n", ProjectSkill.Read(_root, Data)!.Text);

        Assert.Null(ProjectSkill.Save(_root, Data, "   ", ProjectSkill.Read(_root, Data)!.Version));
        Assert.False(File.Exists(ProjectSkill.FilePath(_root, Data)));
    }

    [Theory]
    [InlineData("Use ghp_abcdefghijklmnopqrstuvwxyz0123456789 to push.")]
    [InlineData("Clone https://user:hunter2@example.com/repo.git")]
    [InlineData("The test database: password=hunter2")]
    public void A_credential_is_refused(string text)
    {
        Assert.Throws<ProjectSkillException>(() => ProjectSkill.Save(_root, Data, text, version: null));
        Assert.Null(ProjectSkill.Read(_root, Data));
    }

    [Fact]
    public void Paths_hosts_and_talk_about_tokens_are_ordinary_content()
    {
        var text = "Logs are in C:\\logs\\app. The API is at https://example.com. Ask the owner for a token.";

        Assert.NotNull(ProjectSkill.Save(_root, Data, text, version: null));
    }

    [Fact]
    public void A_skill_over_the_limit_is_refused_and_one_edited_by_hand_is_cut()
    {
        var text = new string('a', ProjectSkill.MaxChars + 10);

        Assert.Throws<ProjectSkillException>(() => ProjectSkill.Save(_root, Data, text, version: null));
        Assert.Contains("[cut:", ProjectSkill.Block(text), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_runner_appends_the_skill_to_the_system_prompt_and_keeps_the_capabilities()
    {
        var inner = new RecordingRunner();
        var runner = new ProjectSkillRunner(inner, _root, Data);
        var request = new AgentRunRequest(AgentRole.Reviewer, _root, "You review.", "The diff.", new RoleConfig(), [], null, _root);

        await runner.RunAsync(request, CancellationToken.None);
        Assert.Same(request, inner.Last);

        ProjectSkill.Save(_root, Data, "Ask before publishing.", version: null);
        await runner.RunAsync(request, CancellationToken.None);

        Assert.StartsWith("You review.\n\n" + ProjectSkill.Heading, inner.Last!.SystemPrompt.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Contains("Ask before publishing.", inner.Last.SystemPrompt, StringComparison.Ordinal);
        Assert.Equal("The diff.", inner.Last.Prompt);
        Assert.Equal(inner.Capabilities, runner.Capabilities);
    }

    private sealed class RecordingRunner : IAgentRunner
    {
        public AgentRunRequest? Last { get; private set; }

        public AgentCapabilities Capabilities => AgentCapabilities.Resume | AgentCapabilities.ReportsTokens;

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct)
        {
            Last = request;
            return Task.FromResult<AgentRunResult>(null!);
        }
    }
}
