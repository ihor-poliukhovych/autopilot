namespace Autopilot.Core.Pipeline;

/// <param name="Key">The statement without layout: two spellings of it are equal.</param>
/// <param name="Shown">The statement as a person reads it.</param>
internal readonly record struct FlowItem(string Key, string Shown);

/// <summary>Code that runs only under a condition, or whose failures a <c>catch</c> takes.</summary>
/// <param name="From">What the region holds starts after this position.</param>
/// <param name="To">What the region holds ends before this position.</param>
/// <param name="Group">The statement it is a part of: only one branch of an <c>if</c> runs.</param>
/// <param name="Guarded">The body of a <c>try</c>, seen from one of its <c>catch</c> clauses.</param>
internal sealed record FlowRegion(int From, int To, int Group, FlowItem Item, bool Guarded = false)
{
    public bool Holds(int at) => From < at && at < To;
}

/// <summary>A <c>return</c> or a <c>throw</c> with the end of its statement.</summary>
internal sealed record FlowJump(int From, int To, FlowItem Item, bool Throws);

/// <summary>What decides in a test file whether an assertion runs and whether its failure is seen (ADR 0340).</summary>
/// <param name="Functions">The bodies of methods, local functions and lambdas: a <c>return</c> ends only the one it stands in.</param>
internal sealed record TestFlow(List<FlowRegion> Regions, List<FlowJump> Jumps, List<(int From, int To)> Functions)
{
    /// <summary>The statements before or around the position that can keep the code there from running or from failing.</summary>
    public List<FlowItem> At(int at)
    {
        var around = Regions.Where(r => r.Holds(at)).OrderBy(r => r.From).ToList();
        var items = around.Select(r => r.Item).ToList();
        foreach (var jump in Jumps.Where(j => j.To <= at))
        {
            var function = Functions.Where(f => f.From < jump.From && jump.From < f.To).OrderByDescending(f => f.From).FirstOrDefault();
            if (function.From >= at || at >= function.To)
            {
                continue;
            }

            var own = Regions.Where(r => r.Holds(jump.From) && !r.Holds(at)).OrderBy(r => r.From).ToList();
            // In another branch than the position, or thrown inside a "try" that catches.
            if (own.Exists(r => around.Exists(a => a.Group == r.Group) || (jump.Throws && r.Guarded)))
            {
                continue;
            }

            // The conditions of the jump belong to it: "if (a) return;" and "if (b) return;" are two statements.
            var path = own.Where(r => !r.Guarded).Select(r => r.Item).Append(jump.Item).ToList();
            items.Add(new FlowItem(string.Join(' ', path.Select(i => i.Key)), string.Join(' ', path.Select(i => i.Shown))));
        }

        return items;
    }
}
