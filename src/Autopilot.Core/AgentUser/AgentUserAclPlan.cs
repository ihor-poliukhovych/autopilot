using System.Text.RegularExpressions;
using Autopilot.Core.Config;
using Autopilot.Core.Local;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.AgentUser;

/// <summary>Whether a rule grants or refuses a right.</summary>
public enum AclEffect
{
    Allow,
    Deny,
}

/// <summary>The access rights the plan uses, named as Windows names them.</summary>
public enum AclRight
{
    Modify,
    ReadAndExecute,
    Read,
}

/// <summary>One access rule for the agent user on one path. It is only data; nothing here applies it.</summary>
public sealed record AclRule(string Sid, AclEffect Effect, AclRight Right, string Path)
{
    /// <summary>The line <c>autopilot agent-user plan</c> prints: <c>&lt;Allow|Deny&gt; &lt;Right&gt; &lt;path&gt;</c>.</summary>
    public string Format() => $"{Effect} {Right} {Path}";
}

/// <summary>What the plan is computed from. Every path is a full path; none has to exist.</summary>
/// <param name="WorkspaceRoot">The person's workspace folder (database, projects, settings).</param>
/// <param name="WorktreesRoot">The folder that holds the task worktrees.</param>
/// <param name="InstallFolder">The folder with the autopilot program, readable and runnable for the agent user.</param>
/// <param name="AgentSid">The SID of the separate local Windows user, for example <c>S-1-5-21-1-2-3-1001</c>.</param>
/// <param name="ProjectKeys">The registered projects: each has a run-folders directory and settings files in the workspace.</param>
/// <param name="ProfileRoot">The person's profile folder. No rule may be on it or on a folder that contains it.</param>
/// <param name="MainRepositoryRoots">The main repositories of the projects. No rule may reach their <c>.git</c> folder.</param>
public sealed record AgentUserAclInput(
    string WorkspaceRoot,
    string WorktreesRoot,
    string InstallFolder,
    string AgentSid,
    IReadOnlyList<string> ProjectKeys,
    string ProfileRoot,
    IReadOnlyList<string> MainRepositoryRoots);

/// <summary>
/// The access rules a separate local Windows user for agents would need (ADR 0111). A pure function: it returns the
/// rules and never reads or changes an access list. It grants Modify on the worktrees root and on each project's
/// run-folders directory, Read+Execute on the install folder, and denies Read on each project's settings files and its own <c>.mcp.json</c>.
/// It refuses to produce a rule on the person's profile root (or a folder that contains it) or on the main
/// repository's <c>.git</c> folder.
/// </summary>
public static partial class AgentUserAclPlan
{
    /// <summary>The settings files of a project folder in the workspace (the same two files the settings history tracks).</summary>
    public static IReadOnlyList<string> SettingsFileNames { get; } = [AutopilotConfig.FileName, "kb-starters.json"];

    public static IReadOnlyList<AclRule> Create(AgentUserAclInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        Require(input.WorkspaceRoot, "workspace root");
        Require(input.WorktreesRoot, "worktrees root");
        Require(input.InstallFolder, "install folder");
        Require(input.ProfileRoot, "profile root");
        var sid = input.AgentSid ?? string.Empty;
        if (!SidPattern().IsMatch(sid))
        {
            throw new ArgumentException($"\"{input.AgentSid}\" is not a SID. Use the form S-1-5-21-... .", nameof(input));
        }

        var workspace = new Workspace.Workspace(input.WorkspaceRoot);
        var rules = new List<AclRule>
        {
            new(sid, AclEffect.Allow, AclRight.Modify, Full(input.WorktreesRoot)),
        };

        var keys = input.ProjectKeys.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        foreach (var key in keys)
        {
            if (!ProjectRegistry.IsValidKey(key))
            {
                throw new ArgumentException(ProjectRegistry.InvalidKeyMessage(key), nameof(input));
            }

            var runs = Path.Combine(ProjectPaths.OutFolder(workspace.Root, workspace.ProjectFolder(key)), "runs");
            rules.Add(new(sid, AclEffect.Allow, AclRight.Modify, Full(runs)));
        }

        rules.Add(new(sid, AclEffect.Allow, AclRight.ReadAndExecute, Full(input.InstallFolder)));

        foreach (var key in keys)
        {
            // The project's own .mcp.json (ADR 0280) can hold a command and credentials, so it is refused like the settings files.
            foreach (var name in SettingsFileNames.Append(Mcp.ProjectMcpFiles.FileName))
            {
                rules.Add(new(sid, AclEffect.Deny, AclRight.Read, Full(Path.Combine(workspace.ProjectFolder(key), name))));
            }
        }

        Check(rules, input);
        return rules;
    }

    private static void Check(IReadOnlyList<AclRule> rules, AgentUserAclInput input)
    {
        var profile = Full(input.ProfileRoot);
        var gitFolders = input.MainRepositoryRoots.Select(root => Full(Path.Combine(root, ".git"))).ToList();
        foreach (var rule in rules)
        {
            if (Same(rule.Path, profile) || (rule.Effect == AclEffect.Allow && IsUnder(profile, rule.Path)))
            {
                throw new ArgumentException($"The plan would put a rule on the profile folder or a folder that contains it: {rule.Format()}.", nameof(input));
            }

            foreach (var git in gitFolders)
            {
                var reaches = Same(rule.Path, git) || IsUnder(rule.Path, git) || (rule.Effect == AclEffect.Allow && IsUnder(git, rule.Path));
                if (reaches)
                {
                    throw new ArgumentException($"The plan would put a rule on a main repository's .git folder: {rule.Format()}.", nameof(input));
                }
            }
        }
    }

    private static void Require(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"The {name} is empty.");
        }
    }

    private static string Full(string path)
    {
        var full = Path.GetFullPath(path);
        return string.Equals(full, Path.GetPathRoot(full), StringComparison.Ordinal)
            ? full
            : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool Same(string a, string b) => string.Equals(a, b, Comparison);

    /// <summary>True when <paramref name="child"/> is inside <paramref name="parent"/> (not the same folder).</summary>
    private static bool IsUnder(string child, string parent)
    {
        var prefix = parent.EndsWith(Path.DirectorySeparatorChar) ? parent : parent + Path.DirectorySeparatorChar;
        return child.StartsWith(prefix, Comparison) && child.Length > prefix.Length;
    }

    [GeneratedRegex(@"^S-1-\d+(-\d+)+$")]
    private static partial Regex SidPattern();
}
