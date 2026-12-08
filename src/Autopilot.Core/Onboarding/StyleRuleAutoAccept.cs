using System.Security.Cryptography;
using Autopilot.Core.Config;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Onboarding;

/// <summary>
/// The auto setup decision about the Code style proposal (ADR 0119). A proposal that the analyst found no conflict with the
/// repository's own rules for is accepted into the workspace knowledge store, never into the repository; a proposal with a
/// conflict stays pending and the checklist names the conflict. The decision is stored with an undo.
/// </summary>
public static class StyleRuleAutoAccept
{
    /// <summary>The prefix of a proposal source that holds one conflict the analyst marked.</summary>
    public const string ConflictPrefix = OnboardingAnalysisRun.SourcePrefix + "conflict:";

    /// <summary>The conflicts the analyst marked on a proposal (rule file and statement), without the prefix.</summary>
    public static IReadOnlyList<string> ConflictsOf(KbProposal proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        return [.. proposal.SourceTaskIds.Where(s => s.StartsWith(ConflictPrefix, StringComparison.Ordinal)).Select(s => s[ConflictPrefix.Length..])];
    }

    /// <summary>The newest pending Code style proposal of a project, or null.</summary>
    public static KbProposal? PendingStyleProposal(KbProposalStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        var target = OnboardingProposalKinds.CodeStyle.TargetPath;
        return store.List(KbProposalStatus.Pending).LastOrDefault(p => string.Equals(p.TargetPath.Replace((char)92, '/'), target, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Decides about the pending Code style proposal after the analysis, stores the decision and returns it.</summary>
    public static AutoSetupDecision Apply(ProjectRegistry registry, string key, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var store = new KbProposalStore(registry.Workspace, key);
        var decision = Decide(registry, key, store, today);
        ProjectAutoSetupRunner.RecordDecision(registry, key, decision);
        return decision;
    }

    private static AutoSetupDecision Decide(ProjectRegistry registry, string key, KbProposalStore store, DateOnly today)
    {
        var item = ProjectAutoSetup.StyleRuleItem;
        if (PendingStyleProposal(store) is not { } proposal)
        {
            return new(item, AutoSetupOutcomes.NeedsPerson, "No Code style proposal.", "The analysis made no Code style proposal. Analyze the repository on the Knowledge page, or point at the code style document.");
        }

        var conflicts = ConflictsOf(proposal);
        if (conflicts.Count > 0)
        {
            return new(item, AutoSetupOutcomes.NeedsPerson, "The Code style proposal waits for a person.",
                $"It conflicts with the repository's rules: {string.Join("; ", conflicts)}. Review the proposal on the Knowledge page.");
        }

        var root = KbStorage.WorkspaceRoot(registry.Workspace.ProjectFolder(key));
        try
        {
            KbProposalApplier.Accept(store, root, proposal.Id, today);
        }
        catch (KbProposalException e)
        {
            return new(item, AutoSetupOutcomes.NeedsPerson, "The Code style proposal waits for a person.", $"It could not be applied automatically: {e.Message}");
        }

        var file = OnboardingProposalKinds.CodeStyle.TargetPath;
        return new(item, AutoSetupOutcomes.Applied,
            $"The Code style rule {file} was accepted into the workspace knowledge base; the repository is not changed.",
            "The analysis found no conflict with the repository's own rules. Undo deletes the rule while nobody has edited it. A person can copy it into the repository.",
            new AutoSetupUndo(file, Hash(Path.Combine(root, file.Replace('/', Path.DirectorySeparatorChar))), proposal.Id));
    }

    /// <summary>The SHA-256 (hex) of a file's bytes; empty when the file is missing.</summary>
    public static string Hash(string path) =>
        File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : string.Empty;

    /// <summary>Takes back an auto-accepted rule: the file goes only while it has the text that was written, and the proposal is rejected.</summary>
    public static void Undo(KbProposalStore store, string storeRoot, AutoSetupUndo undo)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(undo);
        var full = KbProposalApplier.ResolveTarget(storeRoot, undo.File);
        if (File.Exists(full) && string.Equals(Hash(full), undo.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(full);
            store.Revoke(undo.ProposalId);
        }
    }
}
