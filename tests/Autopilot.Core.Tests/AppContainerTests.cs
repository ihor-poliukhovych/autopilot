using Autopilot.Core.Process;

namespace Autopilot.Core.Tests;

/// <summary>Detection of a redirected %LOCALAPPDATA% (an app container) from sample paths, without Windows APIs.</summary>
public sealed class AppContainerTests
{
    [Theory]
    [InlineData(@"C:\Users\x\AppData\Local\Packages\Claude_pzs8sxrjxfjjc\LocalCache\Local")]
    [InlineData(@"C:\Users\x\AppData\Local\Packages\Claude_pzs8sxrjxfjjc\LocalCache\Local\Autopilot\worktrees")]
    [InlineData(@"c:\users\x\appdata\local\packages\claude_abc\localcache\local")]
    [InlineData(@"C:\USERS\X\APPDATA\LOCAL\PACKAGES\APP\LOCALCACHE\LOCAL")]
    [InlineData("C:/Users/x/AppData/Local/Packages/App/LocalCache/Local")]
    public void Redirected_paths_are_detected(string path) =>
        Assert.True(AppContainer.IsRedirected(path));

    [Theory]
    [InlineData(@"C:\Users\x\AppData\Local")]
    [InlineData(@"C:\Users\x\AppData\Local\Autopilot\worktrees")]
    [InlineData(@"C:\Users\x\AppData\Local\Packages\App")]
    [InlineData(@"D:\LocalCache\Local")]
    [InlineData("/home/x/.local/share")]
    [InlineData("")]
    [InlineData(null)]
    public void Normal_paths_are_not_detected(string? path) =>
        Assert.False(AppContainer.IsRedirected(path));

    [Fact]
    public void A_package_identity_counts_as_a_redirection_even_with_a_normal_path()
    {
        Assert.True(AppContainer.IsRedirected(@"C:\Users\x\AppData\Local", hasPackageIdentity: true));
        Assert.True(AppContainer.IsRedirected(null, hasPackageIdentity: true));
        Assert.False(AppContainer.IsRedirected(@"C:\Users\x\AppData\Local", hasPackageIdentity: false));
    }

    [Fact]
    public void The_warning_texts_say_what_fails_and_how_to_start_the_pool_outside()
    {
        Assert.Contains("builds and git in pool worktrees may fail", AppContainer.WarningDetail, StringComparison.Ordinal);
        Assert.Contains("normal terminal or a scheduled task", AppContainer.WarningFix, StringComparison.Ordinal);
        Assert.Equal(AppContainer.WarningDetail + " " + AppContainer.WarningFix, AppContainer.RunLogWarning);
        Assert.Equal("started inside an app container: builds may fail", AppContainer.PoolStatus);
    }
}
