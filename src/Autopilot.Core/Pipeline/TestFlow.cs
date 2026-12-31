namespace Autopilot.Core.Pipeline;

/// <param name="Key">The statement without layout: two spellings of it are equal.</param>
/// <param name="Shown">The statement as a person reads it.</param>
internal readonly record struct FlowItem(string Key, string Shown)
{
    private const int Longest = 2000;

    /// <summary>This statement with one that belongs to it. A very long text keeps its start and a hash of the rest.</summary>
    public FlowItem Then(FlowItem next, string between = " ") => new(Fold($"{Key} {next.Key}"), Fold(Shown + between + next.Shown));

    private static string Fold(string text) => text.Length <= Longest ? text : $"{text[..200]} \u2026 #{RedTestSnapshot.Hash(text)}";
}

/// <summary>Code that runs only under a condition, or whose failures a <c>catch</c> takes.</summary>
/// <param name="From">What the region holds starts after this position.</param>
/// <param name="To">What the region holds ends before this position.</param>
/// <param name="Group">The statement it is a part of: only one branch of an <c>if</c> runs.</param>
/// <param name="Guarded">The body of a <c>try</c>, seen from one of its <c>catch</c> clauses.</param>
/// <param name="TakesAll">Nothing that is thrown there gets past the clause.</param>
internal sealed record FlowRegion(int From, int To, int Group, FlowItem Item, bool Guarded = false, bool TakesAll = false)
{
    public bool Holds(int at) => From < at && at < To;
}

/// <summary>A statement that can end the test, with the end of that statement.</summary>
internal sealed record FlowJump(int From, int To, FlowItem Item, bool Throws);

/// <summary>What decides in a test file whether an assertion runs and whether its failure is seen (ADR 0340).</summary>
/// <param name="Functions">The bodies of methods, local functions and lambdas: a <c>return</c> ends only the one it stands in.</param>
/// <param name="Finals">Each <c>try</c> with a <c>finally</c>: a <c>return</c> or a <c>throw</c> in the second part drops a failure of the first.</param>
internal sealed record TestFlow(List<FlowRegion> Regions, List<FlowJump> Jumps, List<(int From, int To)> Functions, List<(FlowRegion Body, FlowRegion Final)> Finals)
{
    private ILookup<(int From, int To), FlowJump>? _jumpsOf;

    /// <summary>The statements before or around the position that can keep the code there from running or from failing.</summary>
    public List<FlowItem> At(int at)
    {
        _jumpsOf ??= JumpsByFunction();
        var around = Regions.Where(r => r.Holds(at)).OrderBy(r => r.From).ToList();
        var groups = around.Select(r => r.Group).ToHashSet();
        var items = around.Select(r => r.Item).ToList();
        // Only a jump out of a function that holds the position can skip it.
        var jumps = Functions.Where(f => f.From < at && at < f.To).SelectMany(f => _jumpsOf[f]).ToList();
        foreach (var jump in jumps.Where(j => j.To <= at))
        {
            var own = Regions.Where(r => r.Holds(jump.From) && !r.Holds(at)).OrderBy(r => r.From).ToList();
            // In another branch than the position, or thrown where all is caught.
            if (!own.Exists(r => groups.Contains(r.Group) || (jump.Throws && r.TakesAll)))
            {
                items.Add(Path(own, jump));
            }
        }

        foreach (var (body, final) in Finals.Where(f => f.Body.Holds(at)))
        {
            items.AddRange(jumps.Where(j => final.Holds(j.From) && !(j.Throws && Regions.Exists(r => r.TakesAll && r.From >= final.From && r.Holds(j.From))))
                .Select(j => body.Item.Then(Path([.. Regions.Where(r => r.From >= final.From && r.Holds(j.From)).OrderBy(r => r.From)], j))));
        }

        return items;
    }

    // The conditions of a jump belong to it: "if (a) return;" and "if (b) return;" are two statements.
    private static FlowItem Path(List<FlowRegion> own, FlowJump jump) =>
        own.Where(r => !r.Guarded).Select(r => r.Item).Append(jump.Item).Aggregate((path, item) => path.Then(item));

    // Each jump under the innermost function it stands in. Functions nest, so one pass over both lists finds it.
    private ILookup<(int From, int To), FlowJump> JumpsByFunction()
    {
        var functions = Functions.OrderBy(f => f.From).ToList();
        var open = new Stack<(int From, int To)>();
        var owned = new List<((int From, int To) Function, FlowJump Jump)>();
        var next = 0;
        foreach (var jump in Jumps.OrderBy(j => j.From))
        {
            for (; next < functions.Count && functions[next].From < jump.From; next++)
            {
                while (open.Count > 0 && open.Peek().To <= functions[next].From)
                {
                    open.Pop();
                }

                open.Push(functions[next]);
            }

            while (open.Count > 0 && open.Peek().To <= jump.From)
            {
                open.Pop();
            }

            if (open.Count > 0)
            {
                owned.Add((open.Peek(), jump));
            }
        }

        return owned.ToLookup(o => o.Function, o => o.Jump);
    }
}
