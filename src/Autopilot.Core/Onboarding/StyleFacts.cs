using System.Text.Json;

namespace Autopilot.Core.Onboarding;

/// <summary>One detected style fact: name, value, share of files that follow it (0..1), up to 3 example paths.</summary>
public sealed record StyleFact
{
    public const string Unknown = "unknown";
    public const int MaxExamples = 3;

    public string Name { get; }
    public string Value { get; }
    public double Share { get; }
    public IReadOnlyList<string> ExamplePaths { get; }

    [System.Text.Json.Serialization.JsonConstructor]
    public StyleFact(string name, string? value, double share, IReadOnlyList<string>? examplePaths = null)
    {
        Name = name;
        Value = string.IsNullOrWhiteSpace(value) ? Unknown : value.Trim();
        Share = double.IsNaN(share) ? 0 : Math.Clamp(share, 0, 1);
        ExamplePaths = (examplePaths ?? []).Take(MaxExamples).ToArray();
    }

    public bool IsUnknown => Value == Unknown;

    public static StyleFact UnknownFact(string name) => new(name, Unknown, 0);
}

/// <summary>The style facts document stored in the workspace.</summary>
public sealed record StyleFactsDocument(IReadOnlyList<StyleFact> Facts)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static StyleFactsDocument FromJson(string json) =>
        JsonSerializer.Deserialize<StyleFactsDocument>(json, JsonOptions) ?? new StyleFactsDocument([]);
}
