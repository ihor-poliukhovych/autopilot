using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Prompts;

namespace Autopilot.Core.Tests.PromptBudgets;

/// <summary>
/// Each role prompt has a size budget in prompt-budget.json (UTF-8 bytes, line ends counted as one byte: a Windows checkout turns them into two). A prompt that grows past its budget
/// fails the test until the budget file is updated in the same pull request.
/// </summary>
[Trait("Category", "Convention")]
public sealed class PromptBudgetTests
{
    private const string SecondOpinion = "second-opinion";

    private static string BudgetPath([CallerFilePath] string source = "") =>
        Path.Combine(Path.GetDirectoryName(source)!, "prompt-budget.json");

    private static Dictionary<string, long> LoadBudget()
    {
        var json = File.ReadAllText(BudgetPath());
        return JsonSerializer.Deserialize<Dictionary<string, long>>(json)
            ?? throw new InvalidOperationException("prompt-budget.json is empty.");
    }

    private static IEnumerable<(string Name, string Prompt)> AllPrompts()
    {
        foreach (var role in Enum.GetValues<AgentRole>())
        {
            yield return (role.ToString(), PromptLibrary.SystemPrompt(role));
        }

        yield return (SecondOpinion, PromptLibrary.SecondOpinionSystemPrompt());
    }

    /// <summary>The failure text for one prompt, or null when it fits. Names the role, the size and the budget.</summary>
    internal static string? Check(string name, long size, IReadOnlyDictionary<string, long> budget)
    {
        if (!budget.TryGetValue(name, out var limit))
        {
            return $"Prompt '{name}' has no entry in prompt-budget.json (current size {size} bytes). "
                + "Add one in the same pull request.";
        }

        return size > limit
            ? $"Prompt '{name}' is {size} bytes, over its budget of {limit} bytes. "
                + "Update prompt-budget.json in the same pull request."
            : null;
    }

    [Fact]
    public void Every_role_prompt_fits_its_budget()
    {
        var budget = LoadBudget();
        var failures = AllPrompts()
            .Select(p => Check(p.Name, Encoding.UTF8.GetByteCount(p.Prompt.Replace("\r\n", "\n", StringComparison.Ordinal)), budget))
            .Where(m => m is not null)
            .ToList();

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Theory]
    [InlineData(AgentRole.Implementer)]
    [InlineData(AgentRole.Reviewer)]
    public void Shell_rule_names_exactly_the_characters_the_policy_refuses(AgentRole role)
    {
        var line = PromptLibrary.SystemPrompt(role)
            .Split('\n')
            .Single(l => l.Contains("Shell rule", StringComparison.Ordinal));
        var open = line.IndexOf('`');
        var close = line.IndexOf('`', open + 1);
        var named = line[(open + 1)..close].Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();

        var refused = Autopilot.Core.Policy.ToolPolicyEvaluator.RefusedShellText;
        var single = refused.Where(r => r is not ("`" or "\n" or "\r")).ToHashSet();

        Assert.Equal(single.OrderBy(s => s), named.OrderBy(s => s));
        Assert.Contains("backtick", line);
        Assert.Contains("newlines", line);
        Assert.Contains("timeout parameter", line);
        Assert.Contains("HEAD~1", line);
        Assert.Contains("HEAD^", line);
    }

    [Fact]
    public void Budget_has_one_entry_per_prompt_and_no_stale_ones()
    {
        var budget = LoadBudget();
        var names = AllPrompts().Select(p => p.Name).ToHashSet();
        Assert.Equal(names.OrderBy(n => n), budget.Keys.OrderBy(n => n));
    }

    [Fact]
    public void A_prompt_over_budget_is_reported_with_role_size_budget_and_the_instruction()
    {
        var message = Check("Triage", 120, new Dictionary<string, long> { ["Triage"] = 100 });

        Assert.NotNull(message);
        Assert.Contains("Triage", message);
        Assert.Contains("120", message);
        Assert.Contains("100", message);
        Assert.Contains("same pull request", message);
    }

    [Fact]
    public void A_role_without_a_budget_entry_fails()
    {
        var message = Check("NewRole", 50, new Dictionary<string, long>());

        Assert.NotNull(message);
        Assert.Contains("NewRole", message);
        Assert.Contains("no entry", message);
    }

    [Fact]
    public void A_prompt_at_or_under_budget_passes()
    {
        var budget = new Dictionary<string, long> { ["Triage"] = 100 };
        Assert.Null(Check("Triage", 100, budget));
        Assert.Null(Check("Triage", 10, budget));
    }
}
