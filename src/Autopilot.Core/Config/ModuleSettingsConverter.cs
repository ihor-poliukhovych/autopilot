using System.Text.Json;
using System.Text.Json.Serialization;

namespace Autopilot.Core.Config;

/// <summary>
/// Reads and writes <see cref="ModuleConfig.Settings"/>. A setting is a string, or a list (ADR 0078): a list is kept as
/// its JSON text (<c>["Closed","Removed"]</c>), so the module that owns the key checks it and names what is wrong, and
/// it is written back as a list. Any other kind of value is refused, as before.
/// </summary>
public sealed class ModuleSettingsConverter : JsonConverter<IReadOnlyDictionary<string, string>>
{
    public override IReadOnlyDictionary<string, string> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("The settings of a module must be a JSON object ({ ... }).");
        }

        var settings = new Dictionary<string, string>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var name = reader.GetString()!;
            reader.Read();
            switch (reader.TokenType)
            {
                case JsonTokenType.String:
                    settings[name] = reader.GetString()!;
                    break;
                case JsonTokenType.Null:
                    settings[name] = null!;
                    break;
                case JsonTokenType.StartArray:
                    using (var list = JsonDocument.ParseValue(ref reader))
                    {
                        settings[name] = JsonSerializer.Serialize(list.RootElement, CompactOptions);
                    }

                    break;
                default:
                    throw new JsonException($"The module setting \"{name}\" must be a string or a list of strings.");
            }
        }

        return settings;
    }

    public override void Write(Utf8JsonWriter writer, IReadOnlyDictionary<string, string> value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var (name, text) in value)
        {
            writer.WritePropertyName(name);
            if (text is null)
            {
                writer.WriteNullValue();
            }
            else if (IsList(text))
            {
                writer.WriteRawValue(text, skipInputValidation: true);
            }
            else
            {
                writer.WriteStringValue(text);
            }
        }

        writer.WriteEndObject();
    }

    private static readonly JsonSerializerOptions CompactOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>True when the stored text of a setting is a JSON list, the form <see cref="Read"/> stores a list in.</summary>
    public static bool IsList(string? text)
    {
        if (text is null || !text.AsSpan().TrimStart().StartsWith("["))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Array;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
