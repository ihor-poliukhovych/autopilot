using Autopilot.Core.Gate;

namespace Autopilot.Core.Tests.Gate;

public class OtherLanguageTestsTests
{
    private static readonly string[] TestPaths = ["tests/**"];

    private static FileChange Changed(string path, int added = 5) => new(path, FileChangeKind.Modified, added, 0);

    [Theory]
    [InlineData("tests/test_report.py", true)]
    [InlineData("tests/TEST_REPORT.PY", true)]
    [InlineData("tests/App.test.tsx", true)]
    [InlineData("tests/App.Tests/Helpers.cs", false)]
    [InlineData("tests/App.Tests/Helpers.fs", false)]
    [InlineData("tests/App.Tests/App.Tests.csproj", false)]
    [InlineData("tests/data.json", false)]
    [InlineData("tests/py", false)]
    public void Only_web_and_python_files_are_in_another_language(string path, bool expected)
    {
        Assert.Equal(expected, OtherLanguageTests.IsOther(path));
    }

    [Theory]
    [InlineData("tests/App.Tests/Helpers.cs")]
    [InlineData("tests/data.json")]
    public void A_file_the_gate_judges_next_to_a_python_test_keeps_the_dotnet_rule(string other)
    {
        FileChange[] changes = [Changed("tests/test_report.py"), Changed(other)];

        Assert.Empty(OtherLanguageTests.HeldForPerson(changes, TestPaths, "dotnet test"));
        Assert.Contains(OtherLanguageTests.Added(changes, TestPaths), p => !OtherLanguageTests.IsOther(p));
    }

    [Fact]
    public void Deleted_files_files_without_added_lines_and_files_outside_the_test_paths_do_not_count()
    {
        FileChange[] changes =
        [
            new("tests/test_gone.py", FileChangeKind.Deleted, 0, 9),
            Changed("tests/test_shorter.py", added: 0),
            Changed("tools/report.py"),
        ];

        Assert.Empty(OtherLanguageTests.Added(changes, TestPaths));
        Assert.Empty(OtherLanguageTests.HeldForPerson(changes, TestPaths, "dotnet test"));
    }
}
