using OverTranslate.Services;
using Xunit;

namespace OverTranslate.Tests;

public class OriginalApplicationPasteTests
{
    [Fact]
    public async Task A_ready_target_does_not_wait_for_the_activation_timeout()
    {
        var wait = OriginalApplicationPaste.WaitForTargetAsync(() => true);

        Assert.True(wait.IsCompletedSuccessfully, "A ready target should allow paste in the same dispatcher turn.");
        await wait;
    }

    [Fact]
    public async Task A_target_that_becomes_ready_is_rechecked()
    {
        var checks = 0;

        await OriginalApplicationPaste.WaitForTargetAsync(() => ++checks == 2);

        Assert.Equal(2, checks);
    }

    [Fact]
    public async Task A_target_that_never_becomes_ready_stops_waiting()
    {
        var wait = OriginalApplicationPaste.WaitForTargetAsync(() => false);

        Assert.False(wait.IsCompleted);
        await wait.WaitAsync(TimeSpan.FromSeconds(2));
    }
}
