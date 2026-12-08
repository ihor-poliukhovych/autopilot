namespace Autopilot.Core.Knowledge;

/// <summary>
/// Proposals whose target is <see cref="ProjectSkill.Address"/>. They change the project skill next to the settings, not a
/// file in the repository: a new entry carries the whole text (the project has none yet), a change carries a unified diff.
/// <see cref="KbProposalApplier"/> sends them here.
/// </summary>
internal static class ProjectSkillProposals
{
    public static string? CannotApplyReason(string projectRoot, string? dataFolder, KbProposal proposal)
    {
        try
        {
            _ = Result(ProjectSkill.Read(projectRoot, dataFolder), proposal);
            return null;
        }
        catch (KbProposalException e)
        {
            return e.Message;
        }
    }

    /// <summary>The skill as it reads after the proposal, or null when it does not apply.</summary>
    public static string? AfterText(string projectRoot, string? dataFolder, KbProposal proposal)
    {
        try
        {
            return Result(ProjectSkill.Read(projectRoot, dataFolder), proposal);
        }
        catch (KbProposalException)
        {
            return null;
        }
    }

    /// <summary>Writes the proposal, or <paramref name="editedText"/> in its place, and marks it accepted.</summary>
    public static KbProposal Accept(KbProposalStore store, string projectRoot, string? dataFolder, KbProposal proposal, string? editedText = null)
    {
        var current = ProjectSkill.Read(projectRoot, dataFolder);
        var text = editedText ?? Result(current, proposal);
        try
        {
            ProjectSkill.Save(projectRoot, dataFolder, text, current?.Version);
        }
        catch (ProjectSkillException e)
        {
            throw new KbProposalException(e.Message);
        }

        var decided = editedText is null ? store.Accept(proposal.Id) : store.AcceptEdited(proposal.Id, editedText);
        if (!decided)
        {
            throw new KbProposalException($"Proposal {proposal.Id} was decided meanwhile; the project skill was already written.");
        }

        return store.Get(proposal.Id) ?? proposal;
    }

    private static string Result(ProjectSkillDocument? current, KbProposal proposal) => proposal.Kind switch
    {
        KbProposalKind.NewEntry when current is null => proposal.Content,
        KbProposalKind.NewEntry => throw new KbProposalException("The project already has a skill; a new one would overwrite it."),
        KbProposalKind.ChangeEntry when current is not null => KbProposalApplier.ApplyDiff(current.Text, proposal.Content),
        KbProposalKind.ChangeEntry => throw new KbProposalException("The project has no skill to change."),
        _ => throw new KbProposalException("The project skill cannot be marked as stale."),
    };
}
