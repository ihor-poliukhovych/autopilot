using Autopilot.Core.Pipeline;

namespace Autopilot.Core.Tests.Pipeline;

/// <summary>
/// The search for helpers of other files stays in the worktree and ends: no link is followed, and what cannot be read is left
/// out, so it changes nothing that is reported (ADR 0303).
/// </summary>
public sealed class AssertionProjectScanTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "autopilot-scan-" + Guid.NewGuid().ToString("N"));

    private readonly string _outside = Path.Combine(Path.GetTempPath(), "autopilot-scan-outside-" + Guid.NewGuid().ToString("N"));

    private const string Before = "public class T\n{\n    [Fact]\n    public void One()\n    {\n        Support.Check(1);\n        Away(1);\n    }\n}\n";

    private static readonly string Now = Before.Replace("(1);", "(2);", StringComparison.Ordinal);

    private const string Support = "public static class Support\n{\n    public static void Check(int v) => Assert.Equal(1, v);\n}\n";

    public AssertionProjectScanTests()
    {
        Write(_root, "tests/Tests.csproj", "<Project />");
        Write(_root, "tests/Support.cs", Support);
        Write(_root, "tests/sub/T.cs", Now);
        Write(_outside, "Away.cs", "public static class Far\n{\n    public static void Away(int v) => Assert.Equal(1, v);\n}\n");
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
        Directory.Delete(_outside, recursive: true);
    }

    private static void Write(string root, string name, string text)
    {
        var full = Path.Combine(root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private string[] Listed()
    {
        var check = RedTestGuard.CheckExisting(new RedTestSnapshot([new("tests/sub/T.cs", Before)]), _root, ["T.cs: changed"]);
        return [.. check.Findings.Select(f => f.RuleId + " " + f.Message), .. check.Changes.Select(c => c.Old + " -> " + c.New)];
    }

    private bool Link(string name, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_root, name), target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // Windows without the right to make links.
        }
    }

    [Fact]
    public void Two_links_that_form_a_loop_end_and_change_nothing()
    {
        var plain = Listed();
        Assert.Contains("Support.Check(1); -> Support.Check(2);", plain);
        if (!Link("tests/a", ".") || !Link("tests/b", "."))
        {
            return;
        }

        Assert.Equal(plain, Listed());
    }

    [Fact]
    public void A_link_to_a_folder_outside_is_not_followed()
    {
        var plain = Listed();
        if (!Link("tests/far", _outside))
        {
            return;
        }

        Assert.Equal(plain, Listed());
        Assert.DoesNotContain("Away(1); -> Away(2);", plain);
    }

    [Theory]
    [InlineData("tests/closed", true)]
    [InlineData("tests/Closed.cs", false)]
    [InlineData("tests/Closed.csproj", false)]
    public void A_folder_or_file_that_cannot_be_read_changes_nothing(string name, bool folder)
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            return;
        }

        var plain = Listed();
        var full = Path.Combine(_root, name);
        Write(_root, folder ? name + "/Hidden.cs" : name, "public class Hidden\n{\n}\n");
        var mode = File.GetUnixFileMode(full);
        File.SetUnixFileMode(full, UnixFileMode.None);
        try
        {
            Assert.Equal(plain, Listed());
        }
        finally
        {
            File.SetUnixFileMode(full, mode);
        }
    }

    // The search for the project file lists the folders above the test file: one that may be entered but not listed is passed.
    [Fact]
    public void A_folder_of_the_test_file_that_cannot_be_listed_changes_nothing()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            return;
        }

        var plain = Listed();
        var full = Path.Combine(_root, "tests/sub");
        var mode = File.GetUnixFileMode(full);
        File.SetUnixFileMode(full, UnixFileMode.UserExecute);
        try
        {
            Assert.Equal(plain, Listed());
        }
        finally
        {
            File.SetUnixFileMode(full, mode);
        }
    }
}
