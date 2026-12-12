using Autopilot.Core.Config;

namespace Autopilot.Core.Tests.Config;

/// <summary>The <c>publisher.draft</c> setting: default true, false is read, anything that is not true or false is refused.</summary>
public sealed class PublisherConfigTests
{
    [Theory]
    [InlineData("{}", true)]
    [InlineData("{ \"publisher\": {} }", true)]
    [InlineData("{ \"publisher\": { \"draft\": true } }", true)]
    [InlineData("{ \"publisher\": { \"draft\": false } }", false)]
    public void Draft_is_true_unless_the_file_says_false(string json, bool draft) =>
        Assert.Equal(draft, ConfigLoader.Parse(json).Publisher.Draft);

    [Theory]
    [InlineData("{ \"publisher\": { \"draft\": \"no\" } }")]
    [InlineData("{ \"publisher\": { \"draft\": null } }")]
    public void A_value_that_is_not_true_or_false_is_refused_with_the_field_name(string json) =>
        Assert.Contains("publisher", Assert.Throws<ConfigException>(() => ConfigLoader.Parse(json)).Message, StringComparison.Ordinal);
}
