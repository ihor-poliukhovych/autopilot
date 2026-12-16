using Autopilot.Core.Config;

namespace Autopilot.Web.Tests;

/// <summary>#676: the Settings page can pick the github publisher (ADR 0197) and saving it changes only the publisher.</summary>
public sealed class PublisherSettingsTests
{
    private static AutopilotConfig Local() => new() { Modules = new ModulesConfig { Publisher = new ModuleConfig { Type = "local" } } };

    private static ProjectDraft DraftOf(AutopilotConfig config, string? publisher) =>
        ProjectDraft.FromConfig(config, "web", "Web", "C:/code/web", "local") with { Publisher = publisher };

    [Fact]
    public void Picking_github_needs_no_connection_and_is_saved_as_the_publisher()
    {
        var local = Local();
        var draft = DraftOf(local, "github");

        Assert.Null(draft.PublisherProblem(local));
        var applied = draft.ApplyTo(local);
        Assert.Equal("github", applied.Modules.Publisher.Type);
        Assert.Empty(applied.Modules.Publisher.Settings);
    }

    [Fact]
    public void Picking_github_replaces_the_azure_devops_publisher_settings()
    {
        var ado = new AutopilotConfig
        {
            Modules = new ModulesConfig { Publisher = new ModuleConfig { Type = "azure-devops", Settings = new Dictionary<string, string> { ["organizationUrl"] = "https://dev.azure.com/o" } } },
        };

        var applied = DraftOf(ado, "github").ApplyTo(ado);

        Assert.Equal("github", applied.Modules.Publisher.Type);
        Assert.DoesNotContain("organizationUrl", applied.Modules.Publisher.Settings.Keys);
    }

    [Fact]
    public void A_saved_github_publisher_stays_when_the_form_is_saved_unchanged_or_the_task_source_changes()
    {
        var github = new AutopilotConfig { Modules = new ModulesConfig { Publisher = new ModuleConfig { Type = "github" } } };

        var unchanged = ProjectDraft.FromConfig(github, "web", "Web", "C:/code/web", "local");
        Assert.Equal("github", unchanged.Publisher);
        Assert.Equal("github", unchanged.ApplyTo(github).Modules.Publisher.Type);
        Assert.Equal("github", (unchanged with { Publisher = null, TaskSource = "azure-devops" }).ApplyTo(github).Modules.Publisher.Type);
    }

    [Fact]
    public void Going_back_to_local_from_github_works_and_an_unknown_publisher_is_refused_with_all_three_names()
    {
        var github = new AutopilotConfig { Modules = new ModulesConfig { Publisher = new ModuleConfig { Type = "github" } } };

        Assert.Equal("local", DraftOf(github, "local").ApplyTo(github).Modules.Publisher.Type);

        var problem = DraftOf(Local(), "ftp").PublisherProblem(Local());
        Assert.Equal("The publisher must be \"local\", \"azure-devops\" or \"github\".", problem);
    }
}
