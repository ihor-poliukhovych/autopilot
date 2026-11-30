namespace Autopilot.Cli.Tests;

/// <summary><c>ado mcp</c>: registered under <c>ado</c>; when it cannot start, nothing reaches stdout.</summary>
public sealed class AzureDevOpsMcpCommandTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    private static async Task<(int Exit, string Out, string Err)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await CliApp.RunAsync(args, new CliContext(TextReader.Null, output, error) { DoctorChecksTools = false });
        return (exit, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task Mcp_is_registered_under_ado()
    {
        var help = await RunAsync("ado", "--help");

        Assert.Contains("mcp", help.Out);
    }

    [Fact]
    public async Task Project_without_azure_devops_fails_on_stderr_and_writes_nothing_to_stdout()
    {
        _temp.Write(".autopilot/autopilot.json", "{}");

        var (exit, stdout, stderr) = await RunAsync("ado", "mcp", "--project", _temp.Path);

        Assert.Equal(ExitCodes.Failure, exit);
        Assert.Equal(string.Empty, stdout);
        Assert.Contains("does not use Azure DevOps", stderr);
    }

    [Fact]
    public async Task Bad_azure_devops_settings_fail_on_stderr_and_write_nothing_to_stdout()
    {
        _temp.Write(".autopilot/autopilot.json", """{"modules":{"workItems":{"type":"azure-devops","settings":{}}}}""");

        var (exit, stdout, stderr) = await RunAsync("ado", "mcp", "--project", _temp.Path);

        Assert.Equal(ExitCodes.Failure, exit);
        Assert.Equal(string.Empty, stdout);
        Assert.False(string.IsNullOrWhiteSpace(stderr));
    }
}
