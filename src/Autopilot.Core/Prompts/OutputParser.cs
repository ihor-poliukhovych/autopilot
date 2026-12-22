using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Review;

namespace Autopilot.Core.Prompts;

/// <summary>
/// Turns an agent's structured output into contract records. Uses the structured output when there is
/// one, otherwise the first JSON object found in the result text. Returns false with a reason on failure.
/// </summary>
public static class OutputParser
{
    public static bool TryParseTriage(AgentRunResult run, [NotNullWhen(true)] out TriageResult? result, out string error, IReadOnlyList<string>? acceptanceTests = null, int maxSlices = MaxSlices)
    {
        result = null;
        if (!TryGetObject(run, out var json, out error))
        {
            return false;
        }

        var label = ReadString(json, "label")?.Trim().ToLowerInvariant();
        TriageLabel? parsedLabel = label switch
        {
            "agent-ready" or "agent_ready" or "agentready" => TriageLabel.AgentReady,
            "needs-human" or "needs_human" or "needshuman" => TriageLabel.NeedsHuman,
            _ => null,
        };
        if (parsedLabel is null)
        {
            error = $"triage label \"{label}\" is not agent-ready or needs-human";
            return false;
        }

        var risk = ReadString(json, "risk")?.Trim().ToLowerInvariant() switch
        {
            "low" => RiskLevel.Low,
            "medium" => RiskLevel.Medium,
            _ => RiskLevel.High, // unknown risk is treated as the worst case
        };

        var criteria = ReadList(json, "acceptanceCriteria");
        var reason = ReadString(json, "reason") ?? string.Empty;
        var isQuestion = string.Equals(ReadString(json, "kind")?.Trim(), "investigate", StringComparison.OrdinalIgnoreCase);
        if (isQuestion)
        {
            parsedLabel = TriageLabel.NeedsHuman;
        }

        // An agent-ready item without acceptance criteria cannot be checked; send it to a person.
        var hasTests = acceptanceTests is { Count: > 0 };
        if (parsedLabel == TriageLabel.AgentReady && criteria.Count == 0 && !hasTests)
        {
            parsedLabel = TriageLabel.NeedsHuman;
            reason = "Triage gave no acceptance criteria, so a person must write them. " + reason;
        }

        var options = ReadList(json, "options");
        int? recommended = json.TryGetProperty("recommended", out var rec) && rec.ValueKind == JsonValueKind.Number && rec.TryGetInt32(out var n) && n >= 1 && n <= options.Count ? n : null;
        var topic = ReadString(json, "topic")?.Trim().ToLowerInvariant();
        topic = topic is not null && (topic == PoolCategories.Other || PoolCategories.All.Contains(topic)) ? topic : null;
        var writePaths = ReadList(json, "writePaths")
            .Select(p => p.Replace('\\', '/').Trim('`', ' ', '/'))
            .Where(p => p.Length > 0 && !p.Split('/').Contains(".."))
            .Take(30)
            .ToList();
        var taskPaths = ReadList(json, "taskPaths")
            .Select(p => p.Replace('\\', '/').Trim('`', ' ', '/'))
            .Where(p => p.Length > 0 && !p.Split('/').Contains(".."))
            .Take(30)
            .ToList();
        IReadOnlyList<TriageSlice>? slices = null;
        if (parsedLabel == TriageLabel.AgentReady)
        {
            var plan = ReadSlices(json);
            if (SlicePlanProblem(plan, maxSlices) is { } problem)
            {
                error = SlicePlanRefused + problem;
                return false;
            }

            slices = plan.Count >= MinSlices ? plan : null;
        }

        var reviewEach = slices is not null && TryGetProperty(json, "reviewEachSlice", out var each) && each.ValueKind == JsonValueKind.True;
        // "Already done" is only a claim about a needs-human item: an agent-ready one has work left.
        var alreadyDone = parsedLabel == TriageLabel.NeedsHuman && TryGetProperty(json, "alreadyDone", out var done) && done.ValueKind == JsonValueKind.True;
        result = new TriageResult(parsedLabel.Value, reason.Trim(), criteria, risk, options, recommended, topic, writePaths, slices, reviewEach, hasTests ? acceptanceTests : null, alreadyDone,
            ReadList(json, "optionActions").Select(Autopilot.Core.Tasks.OptionAction.Normalize).Take(options.Count).ToList(), parsedLabel == TriageLabel.AgentReady && taskPaths.Count > 0 ? taskPaths : null,
            ReadOptionProjects(json, options.Count))
        {
            // A question is held as needs-human until its investigation has run, whatever label the model gave.
            Kind = isQuestion ? TaskKind.Investigate : TaskKind.Change,
            Understanding = Blank(ReadString(json, "understanding")),
            Plan = BlankList(ReadList(json, "plan")),
            Testing = BlankList(ReadList(json, "testing")),
            RemoveAcceptanceTests = ReadRemovals(json, hasTests ? acceptanceTests!.Count : 0),
            DescriptionQuality = IsPoorText(json) ? DescriptionQuality.Poor : DescriptionQuality.Ok,
            DescriptionQualityReason = Blank(ReadString(json, "descriptionQualityReason")),
            DetailedDescription = IsPoorText(json) ? ReadDetail(json) : null,
        };
        if (isQuestion)
        {
            result = result with { Label = TriageLabel.NeedsHuman, AcceptanceCriteria = [], WritePaths = [], Slices = null, TaskPaths = null };
        }

        return true;
    }

    /// <summary>Reads <c>removeAcceptanceTests</c>: the numbers of existing acceptance tests, distinct and ascending. Null when none is valid.</summary>
    private static List<int>? ReadRemovals(JsonElement json, int count)
    {
        if (count == 0 || !TryGetProperty(json, "removeAcceptanceTests", out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var numbers = value.EnumerateArray()
            .Where(e => e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out _))
            .Select(e => e.GetInt32())
            .Where(n => n >= 1 && n <= count)
            .Distinct()
            .Order()
            .ToList();
        return numbers.Count == 0 ? null : numbers;
    }

    /// <summary>The fewest and the most slices a slice plan may have. A single slice is no plan.</summary>
    public const int MinSlices = 2;
    public const int MaxSlices = 6;

    /// <summary>
    /// How a triage parse error about the slice plan starts. On it the pipeline runs triage once more with the reason
    /// (<c>AutopilotPipeline.TriageOneAsync</c>); a second refused plan fails the triage.
    /// </summary>
    public const string SlicePlanRefused = "slice plan refused: ";

    // A title that only names a layer of the code, after a leading verb and filler words are dropped.
    private static readonly HashSet<string> LayerWords = new(StringComparer.Ordinal)
    {
        "model", "models", "data model", "data models", "domain model", "domain models", "entity", "entities", "schema", "schemas",
        "database", "db", "migration", "migrations", "database migration", "database migrations", "db migration", "db migrations", "schema migration", "schema migrations", "data","data layer", "persistence", "storage", "repository", "repositories",
        "api", "apis", "endpoint", "endpoints", "backend", "back end", "back-end", "server", "controller", "controllers", "service", "services",
        "ui", "frontend", "front end", "front-end", "view", "views", "page", "pages", "screen", "screens", "component", "components", "style", "styles", "css",
        "test", "tests", "unit tests", "integration tests", "doc", "docs", "documentation", "config", "configuration", "contracts", "types", "interfaces", "dtos",
    };

    private static readonly string[] LeadingWords = ["add", "create", "write", "implement", "build", "update", "make", "set up", "setup", "define", "do", "wire", "all", "the", "new", "every"];

    private static readonly string[] TrailingWords = ["first", "layer", "layers", "only", "then", "changes", "change", "code", "part", "work", "for everything", "for all", "everywhere"];

    /// <summary>
    /// Why a slice plan cannot run, or null when it can (an empty plan or one slice is no plan and is fine).
    /// A plan has at most <see cref="MaxSlices"/> slices, each with a title, and no slice may be a bare layer
    /// such as "models", "API" or "UI": each must be a thin end-to-end change.
    /// </summary>
    public static string? SlicePlanProblem(IReadOnlyList<TriageSlice> plan, int maxSlices = MaxSlices)
    {
        ArgumentNullException.ThrowIfNull(plan);
        maxSlices = Math.Clamp(maxSlices, 1, MaxSlices);
        if (plan.Count > maxSlices)
        {
            var why = maxSlices < MaxSlices ? $" (gate.maxSliceMultiplier is {maxSlices}, and the merge gate never allows more than that many times its size limits)" : string.Empty;
            return $"the plan has {plan.Count} slices; at most {maxSlices} are allowed{why}. Make the slices bigger, or keep the task smaller.";
        }

        if (plan.Count < MinSlices)
        {
            return null;
        }

        for (var i = 0; i < plan.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(plan[i].Title))
            {
                return $"slice {i + 1} has no title.";
            }

            if (IsLayer(plan[i].Title))
            {
                return $"slice {i + 1} \"{plan[i].Title}\" is a layer, not a vertical slice. Each slice must be a thin end-to-end change through every layer it needs, that builds, passes its tests and adds behaviour a test proves; the first slice is the tracer bullet through all layers.";
            }
        }

        return null;
    }

    /// <summary>True when the title only names a layer (for example "Models", "Add the API layer", "UI first").</summary>
    public static bool IsLayer(string title)
    {
        var text = new string((title ?? string.Empty).ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) || c is '-' ? c : ' ').ToArray());
        text = string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        bool changed;
        do
        {
            changed = false;
            foreach (var word in LeadingWords)
            {
                if (text.StartsWith(word + " ", StringComparison.Ordinal))
                {
                    text = text[(word.Length + 1)..];
                    changed = true;
                }
            }

            foreach (var word in TrailingWords)
            {
                if (text.EndsWith(" " + word, StringComparison.Ordinal))
                {
                    text = text[..^(word.Length + 1)];
                    changed = true;
                }
            }
        }
        while (changed);

        return LayerWords.Contains(text);
    }

    private static List<TriageSlice> ReadSlices(JsonElement json)
    {
        var slices = new List<TriageSlice>();
        if (!TryGetProperty(json, "slices", out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return slices;
        }

        foreach (var entry in value.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.String)
            {
                slices.Add(new TriageSlice(entry.GetString()!.Trim(), string.Empty));
            }
            else if (entry.ValueKind == JsonValueKind.Object)
            {
                slices.Add(new TriageSlice((ReadString(entry, "title") ?? string.Empty).Trim(), (ReadString(entry, "description") ?? string.Empty).Trim()));
            }
        }

        return slices;
    }

    /// <summary>
    /// The implementer's optional <c>replan</c>: the current slice was too big, and these slices replace it and the rest of the
    /// plan. False when the answer has none, or it has fewer than two slices (a split needs at least two).
    /// </summary>
    public static bool TryParseReplan(AgentRunResult run, [NotNullWhen(true)] out SliceReplan? result)
    {
        result = null;
        if (!TryGetObject(run, out var json, out _)
            || !TryGetProperty(json, "replan", out var replan) || replan.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var slices = ReadSlices(replan);
        if (slices.Count < MinSlices)
        {
            return false;
        }

        result = new SliceReplan((ReadString(replan, "reason") ?? string.Empty).Trim(), slices);
        return true;
    }

    /// <summary>
    /// The implementer's optional <c>alreadyDone</c>. False when the answer has none, or it has no reason or no evidence entry
    /// with a file and a line of 1 or more (an entry that is not complete is dropped).
    /// </summary>
    public static bool TryParseAlreadyDone(AgentRunResult run, [NotNullWhen(true)] out SliceAlreadyDone? result)
    {
        result = null;
        if (!TryGetObject(run, out var json, out _)
            || !TryGetProperty(json, "alreadyDone", out var done) || done.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var reason = (ReadString(done, "reason") ?? string.Empty).Trim();
        var evidence = new List<AlreadyDoneEvidence>();
        if (TryGetProperty(done, "evidence", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object))
            {
                var file = (ReadString(entry, "file") ?? string.Empty).Trim();
                if (file.Length > 0 && TryGetProperty(entry, "line", out var line) && line.ValueKind == JsonValueKind.Number
                    && line.TryGetInt32(out var number) && number >= 1)
                {
                    evidence.Add(new AlreadyDoneEvidence(file, number, (ReadString(entry, "text") ?? string.Empty).Trim()));
                }
            }
        }

        if (reason.Length == 0 || evidence.Count == 0)
        {
            return false;
        }

        result = new SliceAlreadyDone(reason, evidence);
        return true;
    }

    public static bool TryParseSelfReview(AgentRunResult run, [NotNullWhen(true)] out SelfReview? result, out string error)
    {
        result = null;
        if (!TryGetObject(run, out var json, out error))
        {
            return false;
        }

        var summary = ReadString(json, "summary");
        if (string.IsNullOrWhiteSpace(summary))
        {
            error = "self-review has no summary";
            return false;
        }

        var notFixed = ReadList(json, "notFixed").Where(f => !string.IsNullOrWhiteSpace(f)).ToList();
        result = new SelfReview(summary.Trim(), ReadList(json, "testsThatProveIt"), ReadList(json, "doubts"), ReadAtResults(json))
        {
            NotFixed = notFixed.Count > 0 ? notFixed : null,
            Proof = ReadProof(json),
        };
        return true;
    }

    /// <summary>Most proof items kept from one answer.</summary>
    public const int MaxProofItems = 6;

    /// <summary>Reads <c>proof</c>: {items: [{label, beforeImage, afterImage, before, after}], unavailable}. Null when nothing usable is given.</summary>
    private static ProofReport? ReadProof(JsonElement json)
    {
        if (!TryGetProperty(json, "proof", out var value) || value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        var items = new List<ProofItem>();
        if (TryGetProperty(value, "items", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).Take(MaxProofItems))
            {
                var item = new ProofItem(Clean(ReadString(entry, "label")) ?? "change", Clean(ReadString(entry, "beforeImage")), Clean(ReadString(entry, "afterImage")),
                    Clean(ReadString(entry, "before")), Clean(ReadString(entry, "after")));
                if (item.BeforeImage is not null || item.AfterImage is not null || item.Before is not null || item.After is not null)
                {
                    items.Add(item);
                }
            }
        }

        var unavailable = Clean(ReadString(value, "unavailable"));
        return items.Count == 0 && unavailable is null ? null : new ProofReport(items, unavailable);
    }

    /// <summary>Reads <c>acceptanceTestResults</c>: a list of {acceptanceTest, status, detail}. Null when absent; an entry with an unknown status counts as not-covered.</summary>
    private static IReadOnlyList<AtResult>? ReadAtResults(JsonElement json)
    {
        if (!TryGetProperty(json, "acceptanceTestResults", out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var results = new List<AtResult>();
        foreach (var entry in value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object))
        {
            var name = ReadString(entry, "acceptanceTest")?.Trim();
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            var status = ReadString(entry, "status")?.Trim().ToLowerInvariant().Replace('_', '-') switch
            {
                "passed" => AtStatus.Passed,
                "failed" => AtStatus.Failed,
                "manual" => AtStatus.Manual,
                _ => AtStatus.NotCovered,
            };
            var detail = ReadString(entry, "detail")?.Trim();
            results.Add(new AtResult(name, status, string.IsNullOrEmpty(detail) ? null : detail));
        }

        return results;
    }

    /// <summary>
    /// Reads the reviewer's verdict. Every finding must be a structured object (severity, file, line, text, scenario or ruleId, fix);
    /// a finding that is not, or a severity that is unknown, makes the answer invalid so the caller can ask once more. A well-formed
    /// finding without evidence is not an error: <see cref="ReviewFindingFilter"/> drops it and the reason is kept in <see cref="ReviewResult.Dropped"/>.
    /// <paramref name="seen"/> carries the keys of findings kept in earlier rounds so a repeat is merged.
    /// </summary>
    public static bool TryParseReview(AgentRunResult run, [NotNullWhen(true)] out ReviewResult? result, out string error, ISet<string>? seen = null, IReadOnlyList<string>? earlierIds = null)
    {
        result = null;
        if (!TryGetObject(run, out var json, out error))
        {
            return false;
        }

        var verdict = ReadString(json, "verdict")?.Trim().ToLowerInvariant();
        ReviewVerdict? parsed = verdict switch
        {
            "approve" or "approved" => ReviewVerdict.Approve,
            "request-changes" or "request_changes" or "requestchanges" => ReviewVerdict.RequestChanges,
            _ => null,
        };
        if (parsed is null)
        {
            error = $"review verdict \"{verdict}\" is not approve or request-changes";
            return false;
        }

        if (!TryReadReviewFindings(json, out var raw, out error))
        {
            return false;
        }

        // The verdict is the model's own and stays so. Code decides which findings count: evidence, style, speculation, repeats, the limit.
        var filtered = ReviewFindingFilter.Apply(raw, seen);
        var findings = filtered.Blocking;
        var notes = ReadList(json, "notes");
        if (filtered.Minor.Count > 0)
        {
            notes = [.. notes, $"Minor findings ({filtered.Minor.Count}): {string.Join(" | ", filtered.Minor)}"];
        }

        // Only blocking findings make request-changes. What an approving reviewer lists as findings is a note.
        if (parsed.Value == ReviewVerdict.Approve && findings.Count > 0)
        {
            notes = [.. findings, .. notes];
            findings = [];
        }

        // Problems that came before this change are reported to the person and never block it.
        IReadOnlyList<string> preExisting = [];
        if (TryGetProperty(json, "preExisting", out var pre) && pre.ValueKind != JsonValueKind.Null)
        {
            if (pre.ValueKind != JsonValueKind.Array || pre.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String))
            {
                error = "review field \"preExisting\" is not an array of strings";
                return false;
            }

            preExisting = ReadList(json, "preExisting");
        }

        // A change that contradicts a person's note is never approved, whatever verdict the model gave.
        var contradicts = ReadContradictsPerson(json);
        var verdictValue = parsed.Value;
        if (contradicts is not null)
        {
            verdictValue = ReviewVerdict.RequestChanges;
            findings = [$"Contradicts a person's note or recorded answer: {contradicts}", .. findings];
        }

        result = new ReviewResult(verdictValue, findings, ReadAtResults(json), notes.Count > 0 ? notes : null, filtered.Dropped.Count > 0 ? filtered.Dropped : null,
            preExisting.Count > 0 ? preExisting : null, earlierIds is { Count: > 0 } ? ReadEarlierStatuses(json, earlierIds) : null)
        { ContradictsPerson = contradicts };
        result = result with { Win = ReadRating(json, "win"), ShippingRisk = ReadRating(json, "shippingRisk") };
        return true;
    }

    /// <summary>Reads a rating object ({level, reason}). A missing object or an unknown level gives null.</summary>
    private static ChangeRating? ReadRating(JsonElement json, string name)
    {
        if (!TryGetProperty(json, name, out var value) || value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var level = ChangeRating.NormalizeLevel(ReadString(value, "level"));
        return level is null ? null : new ChangeRating(level, ReadString(value, "reason")?.Trim() ?? string.Empty);
    }

    /// <summary>Reads <c>contradictsPerson</c> ({flag, reason}). Returns the reason (never empty) when the flag is true, else null.</summary>
    private static string? ReadContradictsPerson(JsonElement json)
    {
        if (!TryGetProperty(json, "contradictsPerson", out var value) || value.ValueKind != JsonValueKind.Object
            || !TryGetProperty(value, "flag", out var flag) || flag.ValueKind != JsonValueKind.True)
        {
            return null;
        }

        var reason = ReadString(value, "reason")?.Trim();
        return string.IsNullOrEmpty(reason) ? "the reviewer gave no reason" : reason;
    }

    /// <summary>
    /// Reads <c>earlierFindings</c> (<c>id</c> and <c>status</c> per entry) for the findings the reviewer was shown. Every shown id gets a status,
    /// in the order shown: one the reviewer left out, or gave an unknown status, is <c>still-open</c>. An id that was not shown is ignored.
    /// </summary>
    public static IReadOnlyList<Autopilot.Core.Review.EarlierFindingStatus> ReadEarlierStatuses(JsonElement json, IReadOnlyList<string> earlierIds)
    {
        var given = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (TryGetProperty(json, "earlierFindings", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object))
            {
                var id = ReadString(entry, "id")?.Trim();
                if (!string.IsNullOrEmpty(id))
                {
                    given[id] = Autopilot.Core.Review.ReviewRoundHistory.NormalizeStatus(ReadString(entry, "status"));
                }
            }
        }

        return [.. earlierIds.Select(id => new Autopilot.Core.Review.EarlierFindingStatus(id, given.TryGetValue(id, out var status) ? status : Autopilot.Core.Review.ReviewRoundHistory.StillOpen))];
    }

    private static bool TryReadReviewFindings(JsonElement json, out List<ReviewFinding> findings, out string error)
    {
        findings = [];
        error = string.Empty;
        if (!TryGetProperty(json, "findings", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            error = "review has no findings array";
            return false;
        }

        var index = 0;
        foreach (var entry in list.EnumerateArray())
        {
            index++;
            if (entry.ValueKind != JsonValueKind.Object)
            {
                error = $"review finding {index} is not an object with severity, file, line, text, scenario or ruleId, and fix";
                return false;
            }

            FindingSeverity? severity = ReadString(entry, "severity")?.Trim().ToLowerInvariant() switch
            {
                "blocker" => FindingSeverity.Blocker,
                "major" => FindingSeverity.Major,
                "minor" => FindingSeverity.Minor,
                _ => null,
            };
            var text = ReadString(entry, "text")?.Trim();
            if (severity is null || string.IsNullOrEmpty(text))
            {
                error = $"review finding {index} needs a severity (blocker, major or minor) and a text";
                return false;
            }

            var line = TryGetProperty(entry, "line", out var number) && number.ValueKind == JsonValueKind.Number && number.TryGetInt32(out var parsedLine) ? parsedLine : 0;
            findings.Add(new ReviewFinding(severity.Value, ReadString(entry, "file")?.Trim() ?? string.Empty, line, text, ReadString(entry, "scenario")?.Trim(), ReadString(entry, "ruleId")?.Trim(), ReadString(entry, "fix")?.Trim()));
        }

        return true;
    }

    /// <summary>
    /// Reads the second opinion's findings. A finding without a file, a line, a text, a failing scenario or rule id, or a fix is dropped (a second opinion that cites
    /// nothing cannot be checked), as are style-only and speculative ones, and at most <see cref="SecondOpinionConfig.MaxFindings"/> are kept.
    /// </summary>
    public static bool TryParseSecondOpinion(AgentRunResult run, string model, [NotNullWhen(true)] out SecondOpinion? result, out string error)
    {
        result = null;
        if (!TryGetObject(run, out var json, out error))
        {
            return false;
        }

        var findings = new List<SecondOpinionFinding>();
        if (TryGetProperty(json, "findings", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object))
            {
                var file = ReadString(entry, "file")?.Trim().Replace('\\', '/');
                var text = ReadString(entry, "text")?.Trim();
                if (string.IsNullOrEmpty(file) || string.IsNullOrEmpty(text)
                    || !TryGetProperty(entry, "line", out var line) || line.ValueKind != JsonValueKind.Number
                    || !line.TryGetInt32(out var number) || number < 1)
                {
                    continue;
                }

                // The same evidence rules as the first reviewer: a failing scenario or a rule id, a fix, no style, no guesses.
                var scenario = ReadString(entry, "scenario")?.Trim();
                var ruleId = ReadString(entry, "ruleId")?.Trim();
                var fix = ReadString(entry, "fix")?.Trim();
                if (ReviewFindingFilter.Reject(new ReviewFinding(FindingSeverity.Major, file, number, text, scenario, ruleId, fix)) is not null)
                {
                    continue;
                }

                findings.Add(new SecondOpinionFinding(file, number, text, scenario, ruleId, fix));
                if (findings.Count == SecondOpinionConfig.MaxFindings)
                {
                    break;
                }
            }
        }

        string? Answer(string name) => ReadString(json, name) is { } s && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
        result = new SecondOpinion(model, findings, Answer("meaningfulWin"), Answer("mergeRisk"), Answer("complexity"));
        return true;
    }

    private static bool TryGetObject(AgentRunResult run, out JsonElement json, out string error)
    {
        error = string.Empty;
        if (run.StructuredOutput is { ValueKind: JsonValueKind.Object } structured)
        {
            json = structured;
            return true;
        }

        if (TryExtractObject(run.ResultText, out json))
        {
            return true;
        }

        error = run.Succeeded ? "the agent gave no JSON answer" : $"the agent run failed: {run.Error}";
        return false;
    }

    /// <summary>Finds the first JSON object in free text, for example inside a ```json block.</summary>
    public static bool TryExtractObject(string? text, out JsonElement json)
    {
        json = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        for (var start = text.IndexOf('{', StringComparison.Ordinal); start >= 0; start = text.IndexOf('{', start + 1))
        {
            var end = text.LastIndexOf('}');
            while (end > start)
            {
                try
                {
                    using var document = JsonDocument.Parse(text[start..(end + 1)]);
                    if (document.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        json = document.RootElement.Clone();
                        return true;
                    }
                }
                catch (JsonException)
                {
                    // Try a shorter candidate.
                }

                end = text.LastIndexOf('}', end - 1);
            }
        }

        return false;
    }

    private static string? ReadString(JsonElement json, string name) =>
        TryGetProperty(json, name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>The <c>optionProjects</c> entries in option order, an empty string where an option names no project; null when none does.</summary>
    private static IReadOnlyList<string>? ReadOptionProjects(JsonElement json, int optionCount)
    {
        if (optionCount == 0 || !TryGetProperty(json, "optionProjects", out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var projects = value.EnumerateArray()
            .Take(optionCount)
            .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()!.Trim() : string.Empty)
            .ToList();
        return projects.Any(p => p.Length > 0) ? projects : null;
    }

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    // Anything but "poor" is "ok": the bias is towards leaving a text alone.
    private static bool IsPoorText(JsonElement json) =>
        string.Equals(ReadString(json, "descriptionQuality")?.Trim(), "poor", StringComparison.OrdinalIgnoreCase);

    /// <summary>The <c>detailedDescription</c> object, or null when it says nothing.</summary>
    private static TriageDetail? ReadDetail(JsonElement json)
    {
        if (!TryGetProperty(json, "detailedDescription", out var value) || value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var asked = Blank(ReadString(value, "asked"));
        var context = ReadDetailList(value, "context");
        var expected = ReadDetailList(value, "expected");
        var open = ReadDetailList(value, "openPoints");
        return asked is null && context.Count == 0 && expected.Count == 0 ? null : new TriageDetail(asked ?? string.Empty, context, expected, open);
    }

    private static IReadOnlyList<string> ReadDetailList(JsonElement json, string name) =>
        ReadList(json, name).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.ReplaceLineEndings(" ").Trim()).Take(10).ToList();

    /// <summary>A list for the tracker text: null when empty, at most ten items.</summary>
    private static IReadOnlyList<string>? BlankList(IReadOnlyList<string> items) => items.Count == 0 ? null : items.Take(10).ToList();

    private static IReadOnlyList<string> ReadList(JsonElement json, string name)
    {
        if (!TryGetProperty(json, name, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return value.EnumerateArray()
            .Where(e => e.ValueKind == JsonValueKind.String)
            .Select(e => e.GetString()!.Trim())
            .Where(s => s.Length > 0)
            .ToList();
    }

    private static bool TryGetProperty(JsonElement json, string name, out JsonElement value)
    {
        foreach (var property in json.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }
}
