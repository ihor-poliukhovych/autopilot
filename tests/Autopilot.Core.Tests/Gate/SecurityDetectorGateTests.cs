using Autopilot.Core.Gate;
using Autopilot.Core.Gate.Detectors;

namespace Autopilot.Core.Tests.Gate;

/// <summary>The gate check "security-detectors" of the full pipeline (ADR 0152).</summary>
public sealed class SecurityDetectorGateTests
{
    private static readonly IReadOnlyList<string> TestPaths = ["tests/**"];

    private static readonly GateDecision Passed = new(GateOutcome.Passed, []);

    private static string Diff(string path, params string[] added) =>
        $"diff --git a/{path} b/{path}\nindex 0000000..1111111 100644\n--- a/{path}\n+++ b/{path}\n@@ -1,1 +1,{added.Length + 1} @@\n context\n"
        + string.Concat(added.Select(l => "+" + l + "\n"));

    [Theory]
    [InlineData("build,tests,security-detectors", true)]
    [InlineData("build, Security-Detectors", true)]
    [InlineData("build,tests", false)]
    [InlineData("", false)]
    public void The_check_is_on_only_when_the_checks_parameter_names_it(string checks, bool on) =>
        Assert.Equal(on, SecurityDetectorGate.IsOn(new Dictionary<string, string> { ["checks"] = checks }));

    [Fact]
    public void The_input_holds_only_the_added_lines_of_each_file()
    {
        var input = SecurityDetectorGate.InputOf(Diff("src/A.cs", "var a = 1;", "var b = 2;"));

        var file = Assert.Single(input.Files);
        Assert.Equal("src/A.cs", file.Path);
        Assert.Equal(["var a = 1;", "var b = 2;"], file.AddedLines);
    }

    [Fact]
    public void A_secret_outside_the_test_paths_rejects_a_passed_gate_as_high_risk()
    {
        var decision = SecurityDetectorGate.Apply(Passed, Diff("src/Settings.cs", "var password = \"hunter2-real\";"), TestPaths);

        Assert.Equal(GateOutcome.Rejected, decision.Outcome);
        var finding = Assert.Single(decision.Findings);
        Assert.Equal("security.secret", finding.RuleId);
        Assert.True(finding.HighRisk);
        Assert.Contains("src/Settings.cs", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_input_carries_the_line_numbers_of_the_added_lines()
    {
        var input = SecurityDetectorGate.InputOf(Diff("src/A.cs", "var a = 1;", "var b = 2;"));

        Assert.Equal([2, 3], Assert.Single(input.Files).LineNumbers);
    }

    [Fact]
    public void A_secret_finding_names_the_file_and_line_and_hides_the_value()
    {
        var decision = SecurityDetectorGate.Apply(Passed, Diff("src/Settings.cs", "var a = 1;", "var password = \"hunter2-real\";"), TestPaths);

        var finding = Assert.Single(decision.Findings);
        Assert.Contains("src/Settings.cs:3", finding.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2-real", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_token_endpoint_url_and_a_fake_test_value_are_not_findings_or_warnings()
    {
        var diff = Diff("src/Client.cs", "private const string TokenUrl = \"https://login.example.com/oauth2/token\";")
            + Diff("tests/ClientTests.cs", "private const string Token = \"fake-token-1\";");

        Assert.Same(Passed, SecurityDetectorGate.Apply(Passed, diff, TestPaths));
    }

    [Fact]
    public void A_secret_in_a_test_file_a_new_package_and_a_controller_without_an_access_test_are_warnings()
    {
        var diff = Diff("tests/LoginTests.cs", "var password = \"fixture-pass\";")
            + Diff("src/App.csproj", "<PackageReference Include=\"Some.Package\" Version=\"*\" />")
            + Diff("src/OrdersController.cs", "public IActionResult Get() => Ok();");

        var decision = SecurityDetectorGate.Apply(Passed, diff, TestPaths);

        Assert.Equal(GateOutcome.Passed, decision.Outcome);
        Assert.Empty(decision.Findings);
        Assert.Equal(
            ["security.controller-without-access-test", "security.risky-dependency", "security.risky-dependency", "security.secret"],
            decision.Warnings.Select(w => w.RuleId).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_clean_change_keeps_the_decision_as_it_was()
    {
        var rejected = new GateDecision(GateOutcome.Rejected, [new GateFinding("tests.pass", "failed")]);

        Assert.Same(rejected, SecurityDetectorGate.Apply(rejected, Diff("src/A.cs", "var a = 1;"), TestPaths));
    }
}
