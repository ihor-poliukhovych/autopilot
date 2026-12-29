using System.Text;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Policy;

namespace Autopilot.Core.Prompts;

/// <summary>
/// Writes the <c>gate.alwaysRunTests</c> entries as shell commands the tool policy allows: no quotes and one command per
/// <c>|</c> term of a filter. Every command is checked through <see cref="ToolPolicyEvaluator"/> (the implementer role with the
/// <c>dotnet test</c> prefix); a project or term it refuses is left out and named, because the gate still runs it.
/// </summary>
internal static class AlwaysRunCommands
{
    internal sealed record Listing(IReadOnlyList<string> Commands, IReadOnlyList<string> LeftOut);

    internal static Listing Build(IEnumerable<AlwaysRunTest> entries, CommandsConfig commands)
    {
        var policy = new ToolPolicy(
            AgentRole.Implementer, Path.GetTempPath(), ["Bash"], [], [], ["dotnet test"], 1, string.Empty,
            GateOnlyTestCommand: commands.FullTestsInGateOnly ? commands.Test : null);

        var listed = new List<string>();
        var leftOut = new List<string>();
        foreach (var entry in entries)
        {
            var project = entry.Project.Trim().Replace('\\', '/');
            var filter = entry.Filter?.Trim() ?? string.Empty;
            if (filter.Length == 0)
            {
                Add(listed, leftOut, $"dotnet test {project}", project, policy, project);
                continue;
            }

            // The project alone is probed with a plain filter: a bare dotnet test is the whole suite, which a gate-only project refuses.
            if (!Allowed($"dotnet test {project} --filter Probe", project, policy))
            {
                leftOut.Add($"{project} (filter {filter})");
                continue;
            }

            foreach (var term in filter.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                Add(listed, leftOut, $"dotnet test {project} --filter {term}", term, policy, $"{project} (filter {term})");
            }
        }

        return new Listing(listed, leftOut);
    }

    private static void Add(List<string> listed, List<string> leftOut, string command, string word, ToolPolicy policy, string name)
    {
        if (Allowed(command, word, policy))
        {
            if (!listed.Contains(command, StringComparer.Ordinal))
            {
                listed.Add(command);
            }
        }
        else
        {
            leftOut.Add(name);
        }
    }

    // A word with a blank would be two words for the shell, so it cannot stand for one project path or filter term.
    private static bool Allowed(string command, string word, ToolPolicy policy)
    {
        if (word.Length == 0 || word.Any(char.IsWhiteSpace))
        {
            return false;
        }

        var input = JsonSerializer.SerializeToElement(new { command });
        return ToolPolicyEvaluator.Evaluate(new ToolCall("Bash", input), policy, 1).Allowed;
    }

    internal static void Append(StringBuilder text, IReadOnlyList<AlwaysRunTest> entries, CommandsConfig commands)
    {
        var listing = Build(entries, commands);
        text.AppendLine("Before you finish, run these cheap checks too. The gate runs them first and stops the round when one fails (they are `gate.alwaysRunTests`); run each and fix what it reports:");
        foreach (var command in listing.Commands)
        {
            text.AppendLine($"- `{command}`");
        }

        if (listing.LeftOut.Count > 0)
        {
            text.AppendLine();
            text.AppendLine($"Left out because the tool policy would refuse the command (quotes, `&`, parentheses, a blank or a path outside the worktree): {string.Join("; ", listing.LeftOut.Select(l => $"`{l}`"))}. The gate still runs them.");
        }

        text.AppendLine();
    }
}
