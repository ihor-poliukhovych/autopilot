using Autopilot.ClaudeCode;

namespace Autopilot.Cli.Tests;

/// <summary>ADR 0287: a runner of a project records its sessions in the workspace in use.</summary>
public sealed class RunnerSessionRecordsTests
{
    [Fact]
    public void The_runner_records_sessions_in_the_workspace_and_logs_to_the_error_output()
    {
        var error = new StringWriter();
        var context = new CliContext(TextReader.Null, TextWriter.Null, error);
        var workspace = new Autopilot.Core.Workspace.Workspace(Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")));

        var options = ProjectServices.RunnerOptions(context, new Autopilot.Core.Config.AutopilotConfig(), workspace);
        options.Log!("one line");

        Assert.Equal(Path.Combine(workspace.Root, ClaudeSessionRecords.FolderName), options.Sessions!.Folder);
        Assert.Equal("one line" + Environment.NewLine, error.ToString());
        Assert.Null(ProjectServices.RunnerOptions(context, new Autopilot.Core.Config.AutopilotConfig()).Sessions);
    }
}
