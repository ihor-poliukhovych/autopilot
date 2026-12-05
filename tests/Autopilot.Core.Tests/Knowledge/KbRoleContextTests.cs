using Autopilot.Core.Config;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Prompts;

namespace Autopilot.Core.Tests.Knowledge;

public sealed class KbRoleContextTests
{
    private static KbEntry Entry(string name, string kind = "rule", bool always = false, string[]? roles = null, string[]? tags = null, string? body = null, string? origin = null) =>
        new()
        {
            Path = $"docs/knowledge/{name}.md",
            Title = name,
            Kind = kind,
            Always = always,
            Roles = roles ?? [],
            Tags = tags ?? [],
            Body = body ?? $"# {name}\nBody of {name}.",
            Origin = origin,
        };

    private static readonly KbEntry ForAll = Entry("for-all", always: true);
    private static readonly KbEntry ReviewerOnly = Entry("reviewer-only", always: true, roles: ["reviewer"]);
    private static readonly KbEntry ImplementerOnly = Entry("implementer-only", roles: ["implementer"]);
    private static readonly KbEntry TaggedTriage = Entry("tagged-triage", tags: ["triage"]);
    private static readonly KbEntry NotChosen = Entry("not-chosen", kind: "note");
    private static readonly KbEntry Skill = Entry("deploy-app", kind: "skill", body: "# deploy-app\nDeploys the app safely.\n\nSECRET-SKILL-BODY step one.");

    private static readonly IReadOnlyList<KbEntry> All = [ForAll, ReviewerOnly, ImplementerOnly, TaggedTriage, NotChosen, Skill];

    [Theory]
    [InlineData(AgentRole.Triage, new[] { "for-all", "tagged-triage" })]
    [InlineData(AgentRole.Implementer, new[] { "for-all", "implementer-only" })]
    [InlineData(AgentRole.Reviewer, new[] { "for-all", "reviewer-only" })]
    public void Each_role_gets_always_entries_its_own_role_entries_and_tag_matches_only(AgentRole role, string[] expected)
    {
        var chosen = KbPromptSection.Choose(All, role).Items.Select(i => i.Entry.Title).Order(StringComparer.Ordinal);
        Assert.Equal(expected, chosen);
    }

    [Fact]
    public void Entries_for_other_roles_are_left_out_of_the_prompt()
    {
        var implementer = KbPromptSection.Render(All, AgentRole.Implementer);
        Assert.Contains("Body of implementer-only.", implementer);
        Assert.Contains("Body of for-all.", implementer);
        Assert.DoesNotContain("Body of reviewer-only.", implementer);
        // Not chosen entries are not placed in full; they only appear as a one-line index entry.
        Assert.DoesNotContain("<entry path=\"docs/knowledge/tagged-triage.md\"", implementer);
        Assert.DoesNotContain("<entry path=\"docs/knowledge/not-chosen.md\"", implementer);

        var triage = KbPromptSection.Render(All, AgentRole.Triage);
        Assert.Contains("Body of tagged-triage.", triage);
        Assert.DoesNotContain("Body of implementer-only.", triage);
        Assert.DoesNotContain("Body of reviewer-only.", triage);
    }

    private static List<string> IndexLines(string prompt) =>
        prompt.Replace("\r\n", "\n").Split('\n')
            .SkipWhile(l => l != KbPromptSection.IndexHeading).Skip(1)
            .TakeWhile(l => !l.StartsWith("## ", StringComparison.Ordinal))
            .Where(l => l.StartsWith("- ", StringComparison.Ordinal)).ToList();

    [Fact]
    public void The_index_lists_the_visible_entries_not_placed_in_full_one_line_each()
    {
        var full = Entry("full", always: true);
        var a = Entry("feat-a", kind: "feature", body: "# feat-a\nFirst line of a.");
        var b = Entry("feat-b", kind: "feature", body: "# feat-b\n\nFirst line of b.\nMore.");
        var prompt = KbPromptSection.Render([full, a, b], AgentRole.Implementer);

        Assert.Equal(
            ["- feat-a: First line of a. (docs/knowledge/feat-a.md)", "- feat-b: First line of b. (docs/knowledge/feat-b.md)"],
            IndexLines(prompt));
        Assert.Contains("Load an entry with kb_read, passing its path.", prompt);
    }

    [Fact]
    public void The_index_uses_the_summary_field_and_front_matter_parses_it()
    {
        var parsed = FrontMatter.Parse("docs/knowledge/flaky.md", "---\ntitle: flaky\nkind: feature\nsummary: Tests fail only under load\n---\n# flaky\nBody line.");
        Assert.Equal("Tests fail only under load", parsed.Summary);
        Assert.Null(FrontMatter.Parse("docs/knowledge/x.md", "---\ntitle: x\nkind: feature\n---\nBody.").Summary);

        var line = Assert.Single(IndexLines(KbPromptSection.Render([parsed], AgentRole.Implementer)));
        Assert.Equal("- flaky: Tests fail only under load (docs/knowledge/flaky.md)", line);
    }

    [Fact]
    public void The_index_leaves_out_other_roles_skills_and_adrs()
    {
        var reviewerOnly = Entry("rev", kind: "feature", roles: ["reviewer"]);
        var adr = Entry("some-adr", kind: "adr");
        var shown = Entry("shown", kind: "feature");
        var prompt = KbPromptSection.Render([reviewerOnly, adr, Skill, shown], AgentRole.Implementer);

        var line = Assert.Single(IndexLines(prompt));
        Assert.StartsWith("- shown:", line);
    }

    [Fact]
    public void An_entry_over_the_token_budget_is_in_the_index_and_the_old_text_is_gone()
    {
        var big = Entry("big", always: true, kind: "feature", body: "# big\nBig summary line.\n" + new string('x', KbPromptSection.TokenBudget * 4 + 100));
        var prompt = KbPromptSection.Render([big], AgentRole.Implementer);

        Assert.Equal(["- big: Big summary line. (docs/knowledge/big.md)"], IndexLines(prompt));
        Assert.DoesNotContain("(Some entries were left out at the size limit", prompt);
    }

    [Fact]
    public void The_knowledge_keeper_prompt_asks_for_a_summary_on_new_entries()
    {
        Assert.Contains("summary:", Autopilot.Core.Roles.ClaudeKnowledgeKeeper.SystemPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public void An_always_entry_with_roles_is_kept_from_other_roles()
    {
        Assert.True(KbContextAssembler.IsChosenFor(ReviewerOnly, "reviewer"));
        Assert.False(KbContextAssembler.IsChosenFor(ReviewerOnly, "implementer"));
        Assert.False(KbContextAssembler.IsChosenFor(ReviewerOnly, "triage"));
    }

    [Theory]
    [InlineData(AgentRole.Triage)]
    [InlineData(AgentRole.Implementer)]
    [InlineData(AgentRole.Reviewer)]
    public void Skills_are_listed_with_title_and_description_but_never_with_their_body(AgentRole role)
    {
        var prompt = KbPromptSection.Render(All, role);
        Assert.Contains(KbPromptSection.SkillsHeading, prompt);
        Assert.Contains("- deploy-app: Deploys the app safely.", prompt);
        Assert.Contains("kb_read", prompt);
        Assert.DoesNotContain("SECRET-SKILL-BODY", prompt);
        Assert.DoesNotContain(KbPromptSection.Choose(All, role).Items, i => i.Entry.Kind == "skill");
    }

    [Fact]
    public void Even_an_always_skill_is_not_placed_in_full()
    {
        var always = Skill with { Always = true };
        var prompt = KbPromptSection.Render([always], AgentRole.Implementer);
        Assert.DoesNotContain("SECRET-SKILL-BODY", prompt);
        Assert.DoesNotContain(KbPromptSection.Heading, prompt);
        Assert.Contains("- deploy-app: Deploys the app safely.", prompt);
    }

    [Fact]
    public void A_skill_for_another_role_is_not_listed()
    {
        var reviewerSkill = Skill with { Roles = ["reviewer"] };
        Assert.DoesNotContain("deploy-app", KbPromptSection.Render([reviewerSkill], AgentRole.Implementer));
        Assert.Contains("deploy-app", KbPromptSection.Render([reviewerSkill], AgentRole.Reviewer));
    }

    [Fact]
    public void The_reviewer_gets_one_checklist_item_per_rule_chosen_for_it()
    {
        var prompt = KbPromptSection.Render(All, AgentRole.Reviewer);
        Assert.Contains(KbPromptSection.ChecklistHeading, prompt);
        Assert.Contains("- [ ] for-all", prompt);
        Assert.Contains("- [ ] reviewer-only", prompt);
        Assert.DoesNotContain("- [ ] implementer-only", prompt);
        Assert.DoesNotContain("- [ ] deploy-app", prompt);
        Assert.Equal(2, prompt.Split('\n').Count(l => l.StartsWith("- [ ] ", StringComparison.Ordinal)));
    }

    [Fact]
    public void Only_the_reviewer_gets_a_checklist()
    {
        Assert.DoesNotContain(KbPromptSection.ChecklistHeading, KbPromptSection.Render(All, AgentRole.Implementer));
        Assert.DoesNotContain(KbPromptSection.ChecklistHeading, KbPromptSection.Render(All, AgentRole.Triage));
    }

    [Fact]
    public void The_checklist_is_left_out_when_there_are_no_rules()
    {
        Assert.Equal(string.Empty, KbPromptSection.RenderChecklist([]));
        Assert.Equal(string.Empty, KbPromptSection.RenderChecklist([Entry("ctx", kind: "context", always: true)]));
        var prompt = KbPromptSection.Render([Entry("ctx", kind: "context", always: true), Skill], AgentRole.Reviewer);
        Assert.DoesNotContain(KbPromptSection.ChecklistHeading, prompt);
        Assert.Contains("Body of ctx.", prompt);
    }

    [Fact]
    public void The_reviewer_prompt_carries_the_checklist()
    {
        var item = new WorkItem("001", "Fix", "Body text", []);
        var triage = new TriageResult(TriageLabel.AgentReady, "ok", ["returns 404"], RiskLevel.Low);
        var context = ProjectContext.Empty with { Knowledge = All };

        var prompt = PromptLibrary.ReviewerPrompt(item, triage, "diff --git a/x b/x\n+new line\n", context);

        Assert.Contains(KbPromptSection.ChecklistHeading, prompt);
        Assert.Contains("- [ ] reviewer-only", prompt);
        Assert.DoesNotContain(KbPromptSection.ChecklistHeading, PromptLibrary.ReviewerPrompt(item, triage, "diff", ProjectContext.Empty));
    }

    [Fact]
    public void A_context_file_covered_by_a_knowledge_entry_is_not_added_twice()
    {
        var migrated = Entry("docs-rules", kind: "context", always: true, body: "UNIQUE-RULE-TEXT", origin: "docs/rules.md");
        var context = new ProjectContext("abc123", [new ProjectContextFile("docs/rules.md", "UNIQUE-RULE-TEXT"), new ProjectContextFile("docs/other.md", "OTHER-TEXT")], [], [], false)
        {
            Knowledge = [migrated],
        };

        foreach (var role in new[] { AgentRole.Triage, AgentRole.Implementer, AgentRole.Reviewer })
        {
            var prompt = context.Render(role);
            Assert.Equal(1, Count(prompt, "UNIQUE-RULE-TEXT"));
            Assert.DoesNotContain("<file path=\"docs/rules.md\">", prompt);
            Assert.Contains("<file path=\"docs/other.md\">", prompt);
            Assert.Contains("OTHER-TEXT", prompt);
        }
    }

    [Fact]
    public void A_context_file_that_is_itself_a_knowledge_entry_is_not_added_twice()
    {
        var entry = Entry("conventions", always: true, body: "UNIQUE-KB-TEXT");
        var context = new ProjectContext("abc123", [new ProjectContextFile(entry.Path, "UNIQUE-KB-TEXT")], [], [], false) { Knowledge = [entry] };

        var prompt = context.Render(AgentRole.Implementer);

        Assert.Equal(1, Count(prompt, "UNIQUE-KB-TEXT"));
        Assert.DoesNotContain(ProjectContext.Heading, prompt);
    }

    [Fact]
    public void Without_knowledge_entries_the_context_renders_as_before()
    {
        var context = new ProjectContext("abc123", [new ProjectContextFile("docs/rules.md", "rules text")], [], [], false);
        Assert.Equal(context.Render(), context.Render(AgentRole.Implementer));
    }

    private static KbEntry Adr(string number, string status = "accepted") =>
        Entry($"{number}-decision", kind: "adr", body: $"# {number}. Decision {number}\n\n## Status\n\n{status}\n\n## Context\n\nSECRET-ADR-BODY") with
        {
            Path = $"docs/adr/{number}-decision.md",
            Title = $"{number}. Decision {number}",
        };

    [Theory]
    [InlineData(AgentRole.Triage)]
    [InlineData(AgentRole.Implementer)]
    [InlineData(AgentRole.Reviewer)]
    public void Triage_implementer_and_reviewer_get_the_adr_index_without_the_bodies(AgentRole role)
    {
        var prompt = KbPromptSection.Render([Adr("0001"), Adr("0002", "superseded by 0003")], role);

        Assert.Contains(KbPromptSection.AdrHeading, prompt);
        Assert.Contains("- 0001. Decision 0001 [accepted] (docs/adr/0001-decision.md)", prompt);
        Assert.Contains("- 0002. Decision 0002 [superseded by 0003] (docs/adr/0002-decision.md)", prompt);
        Assert.DoesNotContain("SECRET-ADR-BODY", prompt);
    }

    [Theory]
    [InlineData(AgentRole.Spec)]
    [InlineData(AgentRole.RedTest)]
    public void Other_roles_get_no_adr_index(AgentRole role) =>
        Assert.DoesNotContain(KbPromptSection.AdrHeading, KbPromptSection.Render([Adr("0001")], role));

    [Fact]
    public void The_triage_prompt_asks_whether_the_item_needs_an_adr()
    {
        var system = PromptLibrary.SystemPrompt(AgentRole.Triage);

        Assert.Contains("does this need an ADR?", system);
        Assert.Contains("docs/adr", system);
    }

    [Fact]
    public void The_adr_folder_is_not_write_protected_context()
    {
        Assert.DoesNotContain(ContextPaths.ProtectedPatterns([]), p => p.StartsWith("docs/adr", StringComparison.Ordinal));
    }

    private static int Count(string text, string word)
    {
        var n = 0;
        for (var i = text.IndexOf(word, StringComparison.Ordinal); i >= 0; i = text.IndexOf(word, i + word.Length, StringComparison.Ordinal)) n++;
        return n;
    }
}
