using Autopilot.Core.Config;

namespace Autopilot.Core.Pool;

/// <summary>One queued task in the plan: its wave, and why it waits (null when it can start as soon as a slot is free).</summary>
public sealed record PoolPlanTask(string Id, int Wave, string? WaitsFor, string? Reason, IReadOnlyList<string> Files);

/// <summary>The plan of <c>pool.overlap: strict</c> (ADR 0237): the order of the queue, the waves of tasks that can run together and each wait reason.</summary>
public sealed record PoolPlan(IReadOnlyList<PoolPlanTask> Tasks, IReadOnlyList<IReadOnlyList<string>> Waves, DateTimeOffset At)
{
    public IReadOnlyList<string> Order => [.. Tasks.Select(t => t.Id)];
}

/// <summary>
/// The task analyzer of the strict overlap mode: orders the free tasks (unblocking first, then small ones, then queue order)
/// and builds the plan of waves. It reads only the expected paths and the depends-on links of the tasks.
/// </summary>
public static class PoolPlanner
{
    private const int UnknownSize = 100_000;

    /// <summary>
    /// The ids in start order: the ids in <paramref name="started"/> first (ADR 0075), then the tasks other queued tasks depend on,
    /// then the smaller tasks, then queue order (the order given). A task without a known info counts as large.
    /// </summary>
    public static List<string> Order(IReadOnlyList<string> queue, IReadOnlyDictionary<string, PoolTaskInfo> infos, IReadOnlySet<string> started, PoolConfig? pool = null)
    {
        pool ??= new PoolConfig { Overlap = PoolOverlapModes.Strict };
        var blocking = queue.Where(id => queue.Any(other => other != id && infos.TryGetValue(other, out var o) && o.DependsOn.Contains(id, StringComparer.Ordinal)))
            .ToHashSet(StringComparer.Ordinal);
        var index = queue.Select((id, i) => (id, i)).ToDictionary(p => p.id, p => p.i, StringComparer.Ordinal);

        // A task that overlaps, or depends on, an earlier queued task already waits for it (queue order is its soft dependency),
        // so only the free tasks are reordered; the others keep their queue place behind them.
        bool Free(string id)
        {
            infos.TryGetValue(id, out var info);
            return info?.DependsOn.Any(queue.Contains) != true && !queue.Take(index[id]).Any(before =>
                PathOverlap.Find(info?.Paths ?? ["**"], infos.TryGetValue(before, out var b) ? b.Paths : ["**"], pool.Overlap, pool.SerialPaths) is not null);
        }

        var free = queue.Where(id => started.Contains(id) || Free(id)).ToHashSet(StringComparer.Ordinal);
        return [.. queue
            .OrderBy(id => started.Contains(id) ? 0 : 1)
            .ThenBy(id => free.Contains(id) ? 0 : 1)
            .ThenBy(id => !free.Contains(id) || started.Contains(id) || blocking.Contains(id) ? 0 : 1)
            .ThenBy(id => !free.Contains(id) || started.Contains(id) ? 0 : SizeOf(infos.GetValueOrDefault(id)))
            .ThenBy(id => index[id])];
    }

    /// <summary>The size of a task for ordering: its expected paths, a glob counting more than a file, unknown paths the most.</summary>
    public static int SizeOf(PoolTaskInfo? info) =>
        info is null || info.PathSource == PathSource.Project ? UnknownSize : info.Paths.Sum(p => p.IndexOfAny(['*', '?', '[', '{']) >= 0 ? 10 : 1);

    /// <summary>
    /// The waves of <paramref name="queue"/> (already in start order). Wave 0 holds the tasks that overlap nothing that runs or is
    /// published and not merged; a task overlapping an earlier one, or depending on it, goes into a later wave.
    /// </summary>
    public static PoolPlan Build(IReadOnlyList<string> queue, IReadOnlyDictionary<string, PoolTaskInfo> infos, IReadOnlyCollection<string> running,
        IReadOnlyCollection<string> unmerged, PoolConfig pool, DateTimeOffset at)
    {
        var tasks = new List<PoolPlanTask>();
        var wave = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var id in queue)
        {
            infos.TryGetValue(id, out var info);
            var mine = info?.Paths ?? ["**"];
            var level = 0;
            string? waitsFor = null;
            string? reason = null;
            string[] files = [];
            foreach (var other in running.Concat(unmerged).Where(o => o != id).Distinct(StringComparer.Ordinal))
            {
                if (infos.TryGetValue(other, out var otherInfo) && PathOverlap.Find(mine, otherInfo.Paths, pool.Overlap, pool.SerialPaths) is { } pair)
                {
                    var published = unmerged.Contains(other) && !running.Contains(other);
                    (waitsFor, reason, files) = (other, $"waits for #{other}: {PathOverlap.Describe(pair)}" + (published ? " (published, not merged yet)" : string.Empty), [pair.First]);
                    level = 1;
                    break;
                }
            }

            foreach (var before in tasks)
            {
                if (wave[before.Id] + 1 > level && infos.TryGetValue(before.Id, out var earlier)
                    && PathOverlap.Find(mine, earlier.Paths, pool.Overlap, pool.SerialPaths) is { } hit)
                {
                    level = wave[before.Id] + 1;
                    (waitsFor, reason, files) = (before.Id, $"waits for #{before.Id}: {PathOverlap.Describe(hit)}", [hit.First]);
                }
                else if (info?.DependsOn.Contains(before.Id, StringComparer.Ordinal) == true && wave[before.Id] + 1 > level)
                {
                    level = wave[before.Id] + 1;
                    (waitsFor, reason, files) = (before.Id, $"waits for #{before.Id}: depends-on", []);
                }
            }

            wave[id] = level;
            tasks.Add(new PoolPlanTask(id, level, waitsFor, reason, files));
        }

        var waves = tasks.GroupBy(t => t.Wave).OrderBy(g => g.Key).Select(g => (IReadOnlyList<string>)[.. g.Select(t => t.Id)]).ToList();
        return new PoolPlan(tasks, waves, at);
    }
}
