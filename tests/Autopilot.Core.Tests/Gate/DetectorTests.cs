using Autopilot.Core.Gate.Detectors;

namespace Autopilot.Core.Tests.Gate;

public class DetectorTests
{
    private static DetectorInput In(params (string path, string[] lines)[] files) =>
        new(files.Select(f => new ChangedFile(f.path, f.lines)).ToList());

    [Theory]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----")]
    [InlineData("var k = \"AKIAABCDEFGHIJKLMNOP\";")]
    [InlineData("var password = \"hunter2hunter2\";")]
    [InlineData("\"ApiKey\": \"abcd1234efgh\"")]
    public void Secret_detector_flags_secrets(string line)
    {
        var f = new SecretDetector().Detect(In(("src/A.cs", new[] { line })));
        var finding = Assert.Single(f);
        Assert.Equal("secret", finding.DetectorId);
        Assert.Equal("src/A.cs", finding.FilePath);
        Assert.False(string.IsNullOrEmpty(finding.Message));
    }

    [Theory]
    [InlineData("var password = config[\"Db:Password\"];")]
    [InlineData("var token = Environment.GetEnvironmentVariable(\"TOKEN\");")]
    [InlineData("var x = 1;")]
    public void Secret_detector_ignores_config_reads(string line)
    {
        Assert.Empty(new SecretDetector().Detect(In(("src/A.cs", new[] { line }))));
    }

    [Theory]
    [InlineData("private const string TokenUrl = \"https://login.example.com/oauth2/token\";")]
    [InlineData("const secretEndpoint = 'x'; var SecretUri = \"http://idp.local/secret\";")]
    [InlineData("var body = \"\"\"{\"token_type\":\"Bearer\",\"expires_in\":3600}\"\"\";")]
    public void Secret_detector_does_not_flag_a_url_or_standard_token_metadata(string line)
    {
        Assert.Empty(new SecretDetector().Detect(In(("src/A.cs", new[] { line }))));
    }

    [Theory]
    [InlineData("var Token = \"https://user:hunter2pass@idp.local/token\";")]
    [InlineData("var Token = \"https://idp.local/cb?token=abcdef123456\";")]
    [InlineData("var Token = \"fake-token-1\";")]
    [InlineData("var token_type = \"abcd1234\";")]
    public void Secret_detector_still_judges_the_value_outside_the_test_paths(string line)
    {
        var finding = Assert.Single(new SecretDetector(["tests/**"]).Detect(In(("src/A.cs", new[] { line }))));
        Assert.Equal("secret", finding.DetectorId);
    }

    [Theory]
    [InlineData("private const string DevSecret = \"fake-dev-secret\";")]
    [InlineData("private const string Token = \"fake-token-1\";")]
    public void Secret_detector_does_not_flag_a_fake_value_in_a_test_path(string line)
    {
        var detector = new SecretDetector(["tests/**"]);

        Assert.Empty(detector.Detect(In(("tests/A.Tests.cs", new[] { line }))));
        Assert.Single(detector.Detect(In(("tests/A.Tests.cs", new[] { "var password = \"hunter2-real\";" }))));
    }

    [Fact]
    public void Secret_finding_names_the_line_and_masks_the_value()
    {
        var file = new ChangedFile("src/A.cs", ["var a = 1;", "var password = \"hunter2-real-value\";"]) { LineNumbers = [10, 42] };

        var finding = Assert.Single(new SecretDetector().Detect(new DetectorInput([file])));

        Assert.Equal(42, finding.Line);
        Assert.Contains("line 42", finding.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2-real-value", finding.Message, StringComparison.Ordinal);
        Assert.Contains("****", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Dependency_detector_flags_unlisted_package()
    {
        var f = new RiskyDependencyDetector(new[] { "Good.Pkg" })
            .Detect(In(("a.csproj", new[] { "<PackageReference Include=\"Evil.Pkg\" Version=\"1.0.0\" />" })));
        Assert.Single(f);
        Assert.Equal("risky-dependency", f[0].DetectorId);
    }

    [Theory]
    [InlineData("<PackageReference Include=\"Good.Pkg\" Version=\"*\" />")]
    [InlineData("<PackageReference Include=\"Good.Pkg\" Version=\"1.*\" />")]
    [InlineData("<PackageReference Include=\"Good.Pkg\" Version=\"[1.0,)\" />")]
    public void Dependency_detector_flags_floating_version(string line)
    {
        var f = new RiskyDependencyDetector(new[] { "Good.Pkg" }).Detect(In(("a.csproj", new[] { line })));
        Assert.Single(f);
    }

    [Fact]
    public void Dependency_detector_ignores_allowlisted_pinned()
    {
        var f = new RiskyDependencyDetector(new[] { "Good.Pkg" })
            .Detect(In(("a.csproj", new[] { "<PackageReference Include=\"Good.Pkg\" Version=\"2.3.1\" />" })));
        Assert.Empty(f);
    }

    [Fact]
    public void Controller_detector_flags_without_access_test()
    {
        var f = new ControllerTestDetector().Detect(In(
            ("src/Web/OrdersController.cs", new[] { "// x" }),
            ("tests/OrdersTests.cs", new[] { "Assert.True(true);" })));
        var finding = Assert.Single(f);
        Assert.Equal("src/Web/OrdersController.cs", finding.FilePath);
    }

    [Fact]
    public void Controller_detector_quiet_when_access_test_changed()
    {
        var f = new ControllerTestDetector().Detect(In(
            ("src/Web/OrdersController.cs", new[] { "// x" }),
            ("tests/OrdersTests.cs", new[] { "public void Other_user_gets_403_on_ownership() {}" })));
        Assert.Empty(f);
    }

    [Fact]
    public void Controller_detector_quiet_without_controller()
    {
        Assert.Empty(new ControllerTestDetector().Detect(In(("src/A.cs", new[] { "x" }))));
    }
}
