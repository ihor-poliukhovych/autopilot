using System.Reflection;
using System.Text.Json;

namespace Autopilot.Core.Models;

/// <summary>The known model ids and the built-in default per role, read from the embedded <c>models.json</c>.</summary>
public sealed class KnownModels
{
    private const string ResourceName = "Autopilot.Core.Prompts.models.json";

    private static readonly Lazy<KnownModels> Embedded = new(LoadEmbedded);

    private readonly Dictionary<ModelRole, (string Model, string Effort)> _defaults;

    private KnownModels(IReadOnlyList<string> ids, Dictionary<ModelRole, (string Model, string Effort)> defaults)
    {
        Ids = ids;
        _defaults = defaults;
    }

    public IReadOnlyList<string> Ids { get; }

    /// <summary>The list shipped inside the assembly.</summary>
    public static KnownModels Default => Embedded.Value;

    public bool IsKnown(string? model) =>
        !string.IsNullOrWhiteSpace(model) && Ids.Contains(model.Trim(), StringComparer.OrdinalIgnoreCase);

    public (string Model, string Effort) DefaultFor(ModelRole role) => _defaults[role];

    /// <summary>Parses a models file. Throws <see cref="InvalidOperationException"/> when it is incomplete or wrong.</summary>
    public static KnownModels Parse(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var root = doc.RootElement;
        var ids = new List<string>();
        if (!root.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("models.json needs a \"models\" array.");
        }

        foreach (var entry in models.EnumerateArray())
        {
            var id = entry.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new InvalidOperationException("models.json has a model without an id.");
            }

            ids.Add(id);
        }

        if (!root.TryGetProperty("defaults", out var defaults) || defaults.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("models.json needs a \"defaults\" object.");
        }

        var map = new Dictionary<ModelRole, (string, string)>();
        foreach (var role in Enum.GetValues<ModelRole>())
        {
            var key = JsonNamingPolicy.CamelCase.ConvertName(role.ToString());
            if (!defaults.TryGetProperty(key, out var entry))
            {
                throw new InvalidOperationException($"models.json has no default for {key}.");
            }

            var model = entry.TryGetProperty("model", out var m) ? m.GetString() : null;
            var effort = entry.TryGetProperty("effort", out var e) ? e.GetString() : null;
            if (model is null || !ids.Contains(model, StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"models.json default model for {key} is not in the model list.");
            }

            if (!EffortLevels.IsValid(effort))
            {
                throw new InvalidOperationException($"models.json default effort for {key} must be one of: {string.Join(", ", EffortLevels.All)}.");
            }

            map[role] = (model, effort!);
        }

        // The review-guide step is not a ModelRole (no label or pool setting picks its model); its default is read here.
        (string, string)? guide = null;
        if (defaults.TryGetProperty("reviewGuide", out var g)
            && g.TryGetProperty("model", out var gm) && gm.GetString() is { } guideModel && ids.Contains(guideModel, StringComparer.OrdinalIgnoreCase)
            && g.TryGetProperty("effort", out var ge) && EffortLevels.IsValid(ge.GetString()))
        {
            guide = (guideModel, ge.GetString()!);
        }

        return new KnownModels(ids, map) { ReviewGuideDefault = guide };
    }

    /// <summary>The built-in model and effort of the review-guide wording step; null when models.json has none.</summary>
    public (string Model, string Effort)? ReviewGuideDefault { get; private init; }

    private static KnownModels LoadEmbedded()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource {ResourceName} is missing.");
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
        return Parse(reader.ReadToEnd());
    }
}
