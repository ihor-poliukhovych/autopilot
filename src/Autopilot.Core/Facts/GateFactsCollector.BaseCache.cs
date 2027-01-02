using System.Text.Json;
using Autopilot.Core.Gate;

namespace Autopilot.Core.Facts;

// The files of the gate-base cache.
public sealed partial class GateFactsCollector
{
    /// <summary>
    /// The version of a cache entry. From 4 on a run that failed because of the environment is never stored. An older entry with a
    /// failed run does not say why it failed, so it is not used.
    /// </summary>
    private const int CacheEntryVersion = 4;

    /// <summary>Whether a cached failed run may hold failures of the environment, which its entry cannot tell.</summary>
    private static bool MayHoldEnvironmentFailures(BaseCacheEntry entry) => entry.Version < CacheEntryVersion && (!entry.TestsSucceeded || entry.Failed > 0);

    private string CacheFile(string tree, string testKey) =>
        Path.Combine(BaseCacheFolder!, BaseCacheKey(tree, config.Commands.Build, testKey, ToolVersion) + ".json");

    private static BaseCacheEntry? ReadCache(string file)
    {
        try
        {
            return File.Exists(file) ? JsonSerializer.Deserialize<BaseCacheEntry>(File.ReadAllText(file), CacheJson) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool WriteCache(string file, BaseCacheEntry entry)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, JsonSerializer.Serialize(entry, CacheJson));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static readonly JsonSerializerOptions CacheJson = SharedFormats.IndentedWebJson;

    /// <summary>What the cache file holds.</summary>
    public sealed record BaseCacheEntry(
        int Version,
        string Tree,
        string Build,
        string Test,
        string ToolVersion,
        bool BuildSucceeded,
        bool TestsSucceeded,
        int TrxFiles,
        int Total,
        int Skipped,
        int Failed,
        DateTimeOffset CreatedAt)
    {
        /// <summary>The names of the tests that ran (ADR 0088); null when they were not readable.</summary>
        public IReadOnlyList<string>? TestNames { get; init; }

        /// <summary>The names of the failed tests; null when unknown, as in an entry written before they were stored.</summary>
        public IReadOnlyList<string>? FailedNames { get; init; }

        /// <summary>The head commit whose own gate run made this entry; null for a base result and for an older entry.</summary>
        public string? HeadCommit { get; init; }

        /// <summary>The tests that passed only on a rerun in this run; null for none and for an older entry.</summary>
        public IReadOnlyList<string>? FlakyTests { get; init; }
    }
}
