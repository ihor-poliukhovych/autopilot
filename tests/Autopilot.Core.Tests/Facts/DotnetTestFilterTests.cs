using Autopilot.Core.Facts;

namespace Autopilot.Core.Tests.Facts;

public sealed class DotnetTestFilterTests
{
    [Theory]
    [InlineData("dotnet test App.slnx --filter \"Category!=E2E\"", "dotnet test App.slnx --filter \"(X)&(Category!=E2E)\"")]
    [InlineData("dotnet test App.slnx --filter Category!=E2E --no-build", "dotnet test App.slnx --filter \"(X)&(Category!=E2E)\" --no-build")]
    [InlineData(" dotnet test --filter=Category!=E2E ", "dotnet test --filter \"(X)&(Category!=E2E)\"")]
    [InlineData("dotnet test --filter:Category!=E2E", "dotnet test --filter \"(X)&(Category!=E2E)\"")]
    [InlineData("dotnet test --filter=\"A|(B&C)\" -c Release", "dotnet test --filter \"(X)&(A|(B&C))\" -c Release")]
    [InlineData("dotnet test --filter:\"Name~a b\"", "dotnet test --filter \"(X)&(Name~a b)\"")]
    [InlineData("dotnet test \"my tests\\App.slnx\" --filter Name~a", "dotnet test \"my tests\\App.slnx\" --filter \"(X)&(Name~a)\"")]
    public void The_filter_of_a_command_is_joined_where_it_stands(string command, string joined)
    {
        Assert.Equal(joined, DotnetTestFilter.Read(command).With("X"));
    }

    [Theory]
    [InlineData("dotnet test App.slnx")]
    [InlineData("dotnet test --filter 'Name~a b'")]
    [InlineData("dotnet test --filter='Category!=E2E'")]
    [InlineData("dotnet test --filter \"Name~\\\"a b\\\"\"")]
    [InlineData("dotnet test --filter Name~\\\"a")]
    [InlineData("dotnet test --filter \"Name~a\"b")]
    [InlineData("dotnet test --filter \"Name~a")]
    [InlineData("dotnet test --filter \"$FILTER\"")]
    [InlineData("dotnet test --filter %FILTER%")]
    [InlineData("dotnet test --filter Name~a\\ b")]
    [InlineData("dotnet test --filter \"A)|(B\"")]
    [InlineData("dotnet test --filter \"\"")]
    [InlineData("dotnet test --filter --no-build")]
    [InlineData("dotnet test --filter A --filter=B")]
    [InlineData("dotnet test --filter-not-trait Category=E2E")]
    [InlineData("dotnet test -p:Note=\"a --filter b\"")]
    [InlineData("dotnet test 'a --filter b'")]
    [InlineData("dotnet test -- --filter A")]
    [InlineData("dotnet test --filter")]
    public void A_command_whose_filter_is_not_certain_stays_whole(string command)
    {
        var read = DotnetTestFilter.Read(command);

        Assert.Null(read.Filter);
        Assert.Equal(command + " --filter \"X\"", read.With("X"));
    }

    [Theory]
    [InlineData("dotnet test --filter=Category!=E2E --no-build", "dotnet test --no-build")]
    [InlineData("dotnet test --filter:\"Name~a b\"", "dotnet test")]
    [InlineData("dotnet test --filter='Name~a b'", "dotnet test --filter='Name~a b'")]
    // Read as before, whatever stands in the value.
    [InlineData("dotnet test --filter \"$FILTER\" --no-build", "dotnet test --no-build")]
    [InlineData("dotnet test --filter A --filter B", "dotnet test")]
    public void A_retry_replaces_the_filter_in_each_form_that_can_be_read(string command, string without)
    {
        Assert.Equal(without + " --filter \"FullyQualifiedName~A.One\"", TrxTestCounts.RetryCommand(command, ["A.One"]));
    }
}
