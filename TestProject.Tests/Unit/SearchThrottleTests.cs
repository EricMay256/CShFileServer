using TestProject.FileSystem;
using Xunit;

namespace TestProject.Tests.Unit;

public sealed class SearchThrottleTests
{
    [Fact]
    public async Task A_search_waits_for_a_free_slot_and_a_cancelled_wait_never_starts()
    {
        var throttle = new SearchThrottle(1);
        var first = await throttle.EnterAsync(TestContext.Current.CancellationToken);

        var second = throttle.EnterAsync(TestContext.Current.CancellationToken);
        using var giveUp = new CancellationTokenSource();
        var third = throttle.EnterAsync(giveUp.Token);
        Assert.False(second.IsCompleted);                  // all slots taken: waiting

        giveUp.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => third);

        first.Dispose();
        first.Dispose();                                    // freeing twice must not create a second slot
        (await second).Dispose();
        Assert.True(throttle.EnterAsync(TestContext.Current.CancellationToken).IsCompletedSuccessfully);
        Assert.False(throttle.EnterAsync(TestContext.Current.CancellationToken).IsCompleted);   // still only one slot
    }
}
