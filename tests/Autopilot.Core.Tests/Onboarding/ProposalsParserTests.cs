using Autopilot.Core.Analysis;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Onboarding;
using Autopilot.Core.Onboarding.Prompts;

namespace Autopilot.Core.Tests.Onboarding;

public sealed class ProposalsParserTests : IDisposable
{
    private readonly string _repo = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12])).FullName;

    public void Dispose()
    {
        if (Directory.Exists(_repo)) Directory.Delete(_repo, recursive: true);
    }

    private sealed class FakeAgent(string output, int steps = 2, int tokens = 300) : IAnalystAgent
    {
        public string? LastPrompt { get; private set; }

        public Task<AnalystAgentReply> RunAsync(string prompt, AnalystLimits limits, CancellationToken cancellationToken = default)
        {
            LastPrompt = prompt;
            return Task.FromResult(new AnalystAgentReply(output, steps, tokens));
        }
    }

    private static readonly OnboardingFacts Facts = new(
        [new StyleFact("naming", "PascalCase", 0.9, ["src/A.cs"])],
        new Dictionary<string, ConventionFinding>(),
        []);

    private static string Item(string kind, string files = "[\"src/A.cs\"]", string facts = "[\"naming\"]") =>
        $$"""{"kind": "{{kind}}", "title": "T {{kind}}", "body": "Body of {{kind}}.", "files": {{files}}, "facts": {{facts}}, "reason": "helps"}""";

    private static string Output(params string[] items) => $$"""{"proposals": [{{string.Join(", ", items)}}]}""";

    private Task<AnalystResult> Analyze(string output) =>
        new ProposalsAnalyst(new FakeAgent(output), _repo).AnalyzeAsync(Facts, new AnalystLimits(5, 1000));

    [Fact]
    public void Prompt_asks_for_every_kind_and_for_citations()
    {
        var prompt = AnalystPrompt.Build(Facts, new RepositorySample([new SampledFile("README.md", "hello", 5, false)], 0));

        foreach (var title in new[] { "Code style", "Architecture overview", "Testing approach", "Build and run", "Add a component", "Add an endpoint", "Add a test" })
        {
            Assert.Contains(title, prompt);
        }

        foreach (var id in new[] { "code-style-rule", "architecture-overview", "testing-approach", "build-and-run", "skill-add-component", "skill-add-endpoint", "skill-add-test" })
        {
            Assert.Contains($"`{id}`", prompt);
        }

        Assert.Contains("\"files\"", prompt);
        Assert.Contains("\"facts\"", prompt);
        Assert.Contains("naming: PascalCase", prompt);
        Assert.Contains("### README.md", prompt);
        Assert.Contains("hello", prompt);
    }

    [Theory]
    [InlineData("code-style-rule", "docs/knowledge/rules/code-style.md", "rule")]
    [InlineData("architecture-overview", "docs/knowledge/context/architecture-overview.md", "context")]
    [InlineData("testing-approach", "docs/knowledge/context/testing-approach.md", "context")]
    [InlineData("build-and-run", "docs/knowledge/notes/build-and-run.md", "note")]
    [InlineData("skill-add-component", "docs/knowledge/skills/add-component.md", "skill")]
    [InlineData("skill-add-endpoint", "docs/knowledge/skills/add-endpoint.md", "skill")]
    [InlineData("skill-add-test", "docs/knowledge/skills/add-test.md", "skill")]
    public async Task Fake_agent_output_of_each_kind_parses_into_a_proposal_with_citations(string kind, string path, string entryKind)
    {
        var result = await Analyze("Here you go:\n```json\n" + Output(Item(kind, "[\"src/A.cs\", \"README.md\"]")) + "\n```");

        var p = Assert.Single(result.Proposals);
        Assert.Equal(KbProposalKind.NewEntry, p.Proposal.Kind);
        Assert.Equal(path, p.Proposal.TargetPath);
        Assert.Equal(["src/A.cs", "README.md"], p.Files);
        Assert.Equal(["naming"], p.Facts);
        Assert.Equal("helps", p.Proposal.Reason);
        Assert.Equal((2, 300), (result.StepsUsed, result.TokensUsed));
        var entry = FrontMatter.Parse(path, p.Proposal.Content);
        Assert.True(entry.IsValid, string.Join("; ", entry.Issues.Select(i => i.Message)));
        Assert.Equal(entryKind, entry.Kind);
        Assert.Equal($"T {kind}", entry.Title);
        Assert.Contains($"Body of {kind}.", entry.Body);
    }

    [Fact]
    public void Code_style_rule_is_always_included_for_implementer_and_reviewer()
    {
        var proposals = ProposalsParser.Parse(Output(Item("code-style-rule"), Item("architecture-overview")));

        var style = FrontMatter.Parse("docs/knowledge/rules/code-style.md", proposals[0].Proposal.Content);
        Assert.True(style.Always);
        Assert.Equal(["implementer", "reviewer"], style.Roles);
        var other = FrontMatter.Parse("docs/knowledge/context/architecture-overview.md", proposals[1].Proposal.Content);
        Assert.False(other.Always);
        Assert.Empty(other.Roles);
    }

    [Fact]
    public void Code_style_rule_is_picked_as_always_entry_for_the_implementer_and_reviewer_only()
    {
        var content = ProposalsParser.Parse(Output(Item("code-style-rule")))[0].Proposal.Content;
        var entry = FrontMatter.Parse("docs/knowledge/rules/code-style.md", content);

        bool PickedFor(string role) => entry.Always && (entry.Roles.Count == 0 || entry.Roles.Contains(role, StringComparer.OrdinalIgnoreCase));

        Assert.True(PickedFor("implementer"));
        Assert.True(PickedFor("reviewer"));
        Assert.False(PickedFor("triage"));
    }

    [Theory]
    [InlineData("[]", "[\"naming\"]", "cites no files")]
    [InlineData("[\"src/A.cs\"]", "[]", "cites no facts")]
    [InlineData("[\"  \"]", "[\"naming\"]", "cites no files")]
    public void Proposal_without_citations_is_rejected(string files, string facts, string expected)
    {
        var e = Assert.Throws<ProposalParseException>(() => ProposalsParser.Parse(Output(Item("testing-approach", files, facts))));
        Assert.Contains(expected, e.Message);
        Assert.Contains("Proposal 1 (testing-approach)", e.Message);
    }

    [Fact]
    public void Proposal_with_missing_citation_fields_is_rejected()
    {
        var e = Assert.Throws<ProposalParseException>(() =>
            ProposalsParser.Parse("""{"proposals": [{"kind": "build-and-run", "body": "dotnet build"}]}"""));
        Assert.Contains("cites no files", e.Message);
    }

    [Fact]
    public async Task Unknown_kind_is_rejected_with_the_allowed_kinds()
    {
        var e = await Assert.ThrowsAsync<ProposalParseException>(() => Analyze(Output(Item("code-style-rule"), Item("deploy-guide"))));
        Assert.Contains("Proposal 2 has unknown kind 'deploy-guide'", e.Message);
        Assert.Contains("code-style-rule", e.Message);
        Assert.Contains("skill-add-test", e.Message);
    }

    [Theory]
    [InlineData("", "empty")]
    [InlineData("I could not find anything.", "contains no JSON object")]
    [InlineData("{\"proposals\": [", "contains no JSON object")]
    [InlineData("{\"proposals\": [}", "not valid JSON")]
    [InlineData("{\"items\": []}", "\"proposals\" array")]
    [InlineData("{\"proposals\": {}}", "\"proposals\" array")]
    [InlineData("{\"proposals\": [42]}", "Proposal 1 is not a JSON object")]
    [InlineData("{\"proposals\": [{\"body\": \"x\"}]}", "Proposal 1 has no \"kind\"")]
    [InlineData("{\"proposals\": [{\"kind\": \"build-and-run\", \"files\": [\"a\"], \"facts\": [\"b\"]}]}", "Proposal 1 (build-and-run) has no \"body\"")]
    [InlineData("{\"proposals\": [{\"kind\": \"build-and-run\", \"body\": \"x\", \"files\": \"a\", \"facts\": [\"b\"]}]}", "\"files\" must be an array of strings")]
    [InlineData("{\"proposals\": [{\"kind\": \"build-and-run\", \"body\": \"x\", \"files\": [\"a\"], \"facts\": [1]}]}", "\"facts\" must be an array of strings")]
    public async Task Malformed_output_is_rejected_with_a_clear_message(string output, string expected)
    {
        var e = await Assert.ThrowsAsync<ProposalParseException>(() => Analyze(output));
        Assert.Contains(expected, e.Message);
    }

    [Fact]
    public async Task Analyst_sends_the_bounded_sample_in_the_prompt()
    {
        File.WriteAllText(Path.Combine(_repo, "README.md"), "Run with dotnet test.");
        var agent = new FakeAgent(Output(Item("build-and-run")));

        await new ProposalsAnalyst(agent, _repo).AnalyzeAsync(Facts, new AnalystLimits(5, 1000));

        Assert.Contains("### README.md", agent.LastPrompt);
        Assert.Contains("Run with dotnet test.", agent.LastPrompt);
    }
}
