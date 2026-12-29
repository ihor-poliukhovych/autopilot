using System.Text.Json;

namespace Autopilot.Core;

/// <summary>Formats that several files had their own copy of.</summary>
public static class SharedFormats
{
    /// <summary>The web JSON options (camelCase) on one line. One shared instance: never change it.</summary>
    public static JsonSerializerOptions WebJson { get; } = new(JsonSerializerDefaults.Web);

    /// <summary>The web JSON options (camelCase) with indented output. One shared instance: never change it.</summary>
    public static JsonSerializerOptions IndentedWebJson { get; } = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>
    /// One part of a command line: unchanged when it is not empty and has no white space and no double quote, else wrapped in
    /// double quotes (the empty string too). Nothing inside the part is escaped.
    /// </summary>
    public static string QuoteCommandPart(string part) =>
        part.Length > 0 && part.All(c => !char.IsWhiteSpace(c) && c != '"') ? part : "\"" + part + "\"";
}
