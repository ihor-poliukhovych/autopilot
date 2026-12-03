using Autopilot.Core.Config;
using Autopilot.Core.Gate;

namespace Autopilot.Core.Tests.Gate;

public sealed class ApprovalTierClassifierTests
{
    [Fact]
    public void Every_kind_of_input_gets_a_defined_tier()
    {
        string[][] inputs = [[], [""], ["src/A.cs"], ["docs/a.md"], ["weird/no-extension"]];
        foreach (var paths in inputs)
        {
            var r = ApprovalTierClassifier.Classify(paths);
            Assert.False(string.IsNullOrWhiteSpace(r.Tier));
            Assert.NotNull(r.RequiredGroups);
            Assert.True(r.RequiredPeople >= 0);
        }
    }

    [Fact]
    public void Docs_only_diff_needs_nobody_and_bot_may_approve()
    {
        var r = ApprovalTierClassifier.Classify(["docs/help/start.md", "README.md"]);
        Assert.Equal("docs", r.Tier);
        Assert.Equal(0, r.RequiredPeople);
        Assert.True(r.BotMayApprove);
        Assert.Empty(r.RequiredGroups);
    }

    [Fact]
    public void Code_diff_needs_one_person_and_one_more_on_open_findings()
    {
        var r = ApprovalTierClassifier.Classify(["src/App/Service.cs", "docs/x.md"]);
        Assert.Equal("code", r.Tier);
        Assert.Equal(1, r.RequiredPeople);
        Assert.False(r.BotMayApprove);
        Assert.Equal(1, r.PeopleFor(false));
        Assert.Equal(2, r.PeopleFor(true));
    }

    [Fact]
    public void Sensitive_diff_needs_two_people_one_from_a_named_group()
    {
        var r = ApprovalTierClassifier.Classify(["src/App/Billing/Invoice.cs"]);
        Assert.Equal("sensitive", r.Tier);
        Assert.Equal(2, r.RequiredPeople);
        Assert.Equal(["payments"], r.RequiredGroups);
        Assert.False(r.BotMayApprove);
    }

    [Fact]
    public void Docs_and_billing_together_take_the_sensitive_tier()
    {
        var r = ApprovalTierClassifier.Classify(["docs/guide.md", "src/Billing/Charge.cs", "src/Other.cs"]);
        Assert.Equal("sensitive", r.Tier);
    }

    [Fact]
    public void Declared_low_risk_never_lowers_the_computed_tier()
    {
        var r = ApprovalTierClassifier.Classify(["src/Billing/Charge.cs"], labels: ["low-risk"], risk: RiskLevel.Low);
        Assert.Equal("sensitive", r.Tier);
    }

    [Theory]
    [InlineData(".autopilot/autopilot.json")]
    [InlineData("sub/autopilot.json")]
    [InlineData("src/Autopilot.Core/Gate/MergeGate.cs")]
    public void Policy_and_gate_files_are_the_most_sensitive_tier(string path)
    {
        Assert.Equal("sensitive", ApprovalTierClassifier.Classify([path]).Tier);
    }

    [Theory]
    [InlineData("docs/a/b.html", "docs")]
    [InlineData("CHANGELOG.md", "docs")]
    [InlineData("notes/readme.txt", "docs")]
    [InlineData("src/Program.cs", "code")]
    [InlineData("web/app.js", "code")]
    [InlineData("src/Auth/Login.cs", "sensitive")]
    [InlineData("src/Data/Migrations/001_init.sql", "sensitive")]
    [InlineData(".env.production", "sensitive")]
    [InlineData("api/contracts/v1.json", "sensitive")]
    [InlineData("infra/main.tf", "sensitive")]
    public void Path_listing_says_which_tier_each_path_falls_into(string path, string tier)
    {
        var r = ApprovalTierClassifier.Classify([path]);
        Assert.Equal(tier, r.Tier);
        Assert.Equal(tier, r.TierByPath[path]);
    }

    [Fact]
    public void Comments_only_paths_are_the_lowest_tier()
    {
        var r = ApprovalTierClassifier.Classify(["src/Program.cs"], commentOnlyPaths: ["src/Program.cs"]);
        Assert.Equal("docs", r.Tier);
    }

    [Fact]
    public void Tiers_are_read_from_the_settings_file_and_missing_ones_fall_back()
    {
        var config = ConfigLoader.Parse("""
            { "approval": { "tiers": [
              { "name": "money", "paths": ["pay/**"], "requiredPeople": 3, "requiredGroups": ["fin"], "botMayApprove": false },
              { "name": "rest", "paths": ["**"], "requiredPeople": 1 }
            ] } }
            """);
        var r = ApprovalTierClassifier.Classify(["pay/x.cs", "a.cs"], config);
        Assert.Equal("money", r.Tier);
        Assert.Equal(3, r.RequiredPeople);
        Assert.Equal(["fin"], r.RequiredGroups);

        var none = ConfigLoader.Parse("{ }");
        Assert.Equal("sensitive", ApprovalTierClassifier.Classify(["src/Billing/a.cs"], none).Tier);
    }
}
