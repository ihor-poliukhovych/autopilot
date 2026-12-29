namespace Autopilot.Core.Config;

/// <summary>Checks of <c>sync.onChange</c> (the command hook) and <c>sync.writeBack</c> (the tracker write-back).</summary>
internal static class SyncValidator
{
    public static void OnChange(SyncOnChangeConfig? onChange, List<string> problems)
    {
        if (onChange is null)
        {
            return;
        }

        var hasCommand = !string.IsNullOrWhiteSpace(onChange.Command);
        var events = onChange.Events ?? [];
        foreach (var name in events)
        {
            if (!SyncEvents.All.Contains(name ?? string.Empty, StringComparer.OrdinalIgnoreCase))
            {
                problems.Add($"sync.onChange.events has \"{name}\". Use only: {string.Join(", ", SyncEvents.All)}.");
            }
        }

        if (hasCommand && events.Count == 0)
        {
            problems.Add("sync.onChange.command is set but sync.onChange.events is empty. List the events that run it, or remove the command.");
        }
        else if (!hasCommand && events.Count > 0)
        {
            problems.Add("sync.onChange.events is set but sync.onChange.command is empty. Set the command, or remove the events.");
        }
    }

    public static void WriteBack(SyncWriteBackConfig? writeBack, List<string> problems)
    {
        if (writeBack is null)
        {
            return;
        }

        if (!WriteBackModes.All.Contains(writeBack.Mode ?? string.Empty, StringComparer.OrdinalIgnoreCase))
        {
            problems.Add($"sync.writeBack.mode is \"{writeBack.Mode}\". Use one of: {string.Join(", ", WriteBackModes.All)}.");
        }

        States(writeBack.States, problems);
        FinalComment(writeBack.FinalComment, problems);

        if (writeBack.Language is { } language && !WriteBackLanguages.All.Contains(language.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            problems.Add($"sync.writeBack.language is \"{language}\". Use one of: {string.Join(", ", WriteBackLanguages.All)}.");
        }

        if (writeBack.OnlyVerdict is { } onlyVerdict && !WriteBackVerdicts.All.Contains(onlyVerdict.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            problems.Add($"sync.writeBack.onlyVerdict is \"{onlyVerdict}\". Use one of: {string.Join(", ", WriteBackVerdicts.All)}.");
        }

        if (writeBack.Signature is { } signature && (signature.Contains('\n', StringComparison.Ordinal) || signature.Contains('\r', StringComparison.Ordinal) || signature.Length > 200))
        {
            problems.Add("sync.writeBack.signature must be \"none\" or one line of at most 200 characters.");
        }

        Events(writeBack.Events, problems);
    }

    private static void States(WriteBackStates? states, List<string> problems)
    {
        if (states is null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(states.DoneOn) && !WriteBackStates.DoneOnEvents.Contains(states.DoneOn.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            problems.Add($"sync.writeBack.states.doneOn is \"{states.DoneOn}\". Use one of: {string.Join(", ", WriteBackStates.DoneOnEvents)}.");
        }

        if (!string.IsNullOrWhiteSpace(states.DoneOn) && string.IsNullOrWhiteSpace(states.Done))
        {
            problems.Add("sync.writeBack.states.doneOn is set but states.done is not. Set the done state, or remove doneOn.");
        }
    }

    private static void FinalComment(FinalCommentConfig? final, List<string> problems)
    {
        if (final is null)
        {
            return;
        }

        if (!WriteBackModes.All.Contains(final.Mode ?? string.Empty, StringComparer.OrdinalIgnoreCase))
        {
            problems.Add($"sync.writeBack.finalComment.mode is \"{final.Mode}\". Use one of: {string.Join(", ", WriteBackModes.All)}.");
        }

        if (!FinalCommentLanguages.All.Contains(final.Language ?? string.Empty, StringComparer.OrdinalIgnoreCase))
        {
            problems.Add($"sync.writeBack.finalComment.language is \"{final.Language}\". Use one of: {string.Join(", ", FinalCommentLanguages.All)}.");
        }

        if (!FinalCommentSignatures.All.Contains(final.Signature ?? string.Empty, StringComparer.OrdinalIgnoreCase))
        {
            problems.Add($"sync.writeBack.finalComment.signature is \"{final.Signature}\". Use one of: {string.Join(", ", FinalCommentSignatures.All)}.");
        }
    }

    private static void Events(IReadOnlyDictionary<string, WriteBackRule>? events, List<string> problems)
    {
        foreach (var (name, rule) in events ?? new Dictionary<string, WriteBackRule>())
        {
            if (!SyncEvents.WriteBack.Contains(name ?? string.Empty, StringComparer.OrdinalIgnoreCase))
            {
                problems.Add($"sync.writeBack.events has \"{name}\". Use only: {string.Join(", ", SyncEvents.WriteBack)}.");
                continue;
            }

            if (string.Equals(name, SyncEvents.Triaged, StringComparison.OrdinalIgnoreCase) && rule is not null && rule.IsEmpty)
            {
                continue; // An empty triaged rule writes the built-in comment (ADR 0137).
            }

            if (rule is null || rule.IsEmpty)
            {
                problems.Add($"sync.writeBack.events.{name} writes nothing. Set comment, tag, state or close, or remove the event.");
                continue;
            }

            Rule(name!, rule, problems);
        }
    }

    private static void Rule(string name, WriteBackRule rule, List<string> problems)
    {
        if (!string.IsNullOrWhiteSpace(rule.Close) && !WriteBackCloseReasons.All.Contains(rule.Close.Trim(), StringComparer.Ordinal))
        {
            problems.Add($"sync.writeBack.events.{name}.close is \"{rule.Close}\". Use one of: {string.Join(", ", WriteBackCloseReasons.All)}.");
        }

        if (!string.IsNullOrWhiteSpace(rule.Source) && rule.Source.Trim() is not ("github" or "azure-devops"))
        {
            problems.Add($"sync.writeBack.events.{name}.source is \"{rule.Source}\". Use github or azure-devops, or leave it out.");
        }

        if (!string.IsNullOrWhiteSpace(rule.Close) && string.Equals(rule.Source?.Trim(), "azure-devops", StringComparison.Ordinal))
        {
            problems.Add($"sync.writeBack.events.{name}.close cannot be used for azure-devops, which has no generic close. Set state to the tracker's own state name.");
        }

        foreach (var unknown in Autopilot.Core.Sync.WriteBackTemplate.UnknownPlaceholders(rule.Comment))
        {
            problems.Add($"sync.writeBack.events.{name}.comment uses {{{unknown}}}. The placeholders are: {string.Join(", ", WriteBackPlaceholders.All.Select(p => "{" + p + "}"))}.");
        }

        if (rule.Tag is { } tag && (tag.Contains(';', StringComparison.Ordinal) || tag.Contains(',', StringComparison.Ordinal)))
        {
            problems.Add($"sync.writeBack.events.{name}.tag must be one tag without ';' or ','; got \"{tag}\".");
        }
    }
}
