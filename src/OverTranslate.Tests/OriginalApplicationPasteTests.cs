using OverTranslate.Services;
using OverTranslate.Services.ClipboardHistory;
using OverTranslate.Services.Library;
using System.Runtime.InteropServices;
using Xunit;

namespace OverTranslate.Tests;

public class OriginalApplicationPasteTests
{
    [Theory]
    [InlineData(0, 12u, 1, 12u)]
    [InlineData(0, 0u, 1, 0u)]
    [InlineData(1, 12u, 2, 12u)]
    [InlineData(3, 12u, 3, 0u)]
    public async Task History_publication_retries_only_an_occupied_read(int busyReads, uint sequence, int attempts, uint expected)
    {
        var reads = 0;
        var verified = await ClipboardContent.VerifyPublishedSequenceAsync(() =>
        {
            if (++reads <= busyReads) throw new COMException("fixture busy", LibraryClipboard.ClipboardBusy);
            return sequence;
        }, CancellationToken.None);

        Assert.Equal(expected, verified);
        Assert.Equal(attempts, reads);
    }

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
