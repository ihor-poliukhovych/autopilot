namespace Autopilot.TestSupport;

/// <summary>
/// Tests that change what the whole test process shares: PATH, environment variables, the current folder. The
/// collection never runs next to another test, so nothing else sees the changed value (docs/TESTING.md).
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessStateCollection
{
    public const string Name = "ProcessState";
}

/// <summary>
/// Tests of CPU-bound work with a time limit inside the product (a regex match timeout): they run with no other test
/// of their host, so the other tests do not take the processor from the work under test.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RunsAloneCollection
{
    public const string Name = "RunsAlone";
}
