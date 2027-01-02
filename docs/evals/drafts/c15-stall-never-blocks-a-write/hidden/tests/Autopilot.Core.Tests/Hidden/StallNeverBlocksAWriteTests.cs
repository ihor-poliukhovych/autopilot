using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Policy;

namespace Autopilot.Core.Tests.Hidden;

/// <summary>Hidden acceptance test of case c15: the stall check never denies a file write, the way out of a stall.</summary>
public sealed class StallNeverBlocksAWriteTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "autopilot-stall-hidden", Guid.NewGuid().ToString("N")[..10]);

    public StallNeverBlocksAWriteTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try { Directory.Delete(_folder, true); } catch (IOException) { }
    }

    private ToolPolicy Policy(int stall) => new(
        AgentRole.Implementer, _folder, ["Read", "Bash", "Edit"], ["src/**"], [], ["git status"], 300, Path.Combine(_folder, "tool-calls.count"),
        null, null, stall);

    private static ToolCall Call(string tool, object input) => new(tool, JsonSerializer.SerializeToElement(input));

    [Theory]
    [InlineData("Edit")]
    [InlineData("Write")]
    [InlineData("MultiEdit")]
    [InlineData("NotebookEdit")]
    public void A_file_write_is_never_denied_by_the_stall_check_and_a_read_after_a_change_goes_through(string tool)
    {
        var policy = Policy(stall: 2);
        var stateFile = Path.Combine(_folder, StallTracker.FileName);
        var signature = "a";
        string? Read() => StallTracker.Check(Call("Read", new { file_path = "a" }), policy, stateFile, _ => signature);
        Read();
        Read();
        Assert.NotNull(Read());

        Assert.Null(StallTracker.Check(Call(tool, new { file_path = "a" }), policy, stateFile, _ => signature));
        signature = "b";
        Assert.Null(Read());
    }
}
