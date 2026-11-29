using Autopilot.Cli.Commands;
using Autopilot.Core.Config;

namespace Autopilot.Cli.Tests;

/// <summary>The Azure DevOps preview error in the web UI points to the page the person is on, not to a project's Settings.</summary>
public sealed class UiBackendErrorTextTests
{
    private static ModuleConfig BadModule() => new()
    {
        Type = "azure-devops",
        Settings = new Dictionary<string, string>
        {
            ["organizationUrl"] = "https://dev.azure.com/acme",
            ["project"] = "Shop",
            ["repository"] = "shop",
            ["tokenVariable"] = "NOT_A_VALID_NAME",
        },
    };

    [Fact]
    public async Task Preview_error_points_to_this_page_and_keeps_the_ado_check_command()
    {
        var backend = new UiBackend(new CliContext(TextReader.Null, TextWriter.Null, TextWriter.Null) { DoctorChecksTools = false });

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => backend.PreviewAsync(BadModule(), Path.GetTempPath(), 0, 10, CancellationToken.None));

        Assert.Contains("tokenVariable", ex.Message);
        Assert.Contains("the Azure DevOps values in the task source section on this page", ex.Message);
        Assert.Contains("autopilot ado check", ex.Message);
        Assert.DoesNotContain("Settings", ex.Message);
    }
}
