using Kiitou.Services;

namespace Kiitou.Tests;

public class SingleInstanceTests
{
    private static string UniqueName() => "KiitouTest-" + Guid.NewGuid().ToString("N");

    [Fact]
    public void OnlyTheFirstClaimSucceedsAndTheSecondAsksTheFirstToComeForward()
    {
        string name = UniqueName();
        using var shown = new ManualResetEventSlim();

        using SingleInstance? first = SingleInstance.TryClaim(() => shown.Set(), name);
        SingleInstance? second = SingleInstance.TryClaim(() => { }, name);

        Assert.NotNull(first);
        Assert.Null(second);
        Assert.True(shown.Wait(TimeSpan.FromSeconds(5)), "The running copy was not asked to come forward.");
    }

    [Fact]
    public void EveryLaterStartIsPassedOn()
    {
        string name = UniqueName();
        int requests = 0;
        using var third = new CountdownEvent(3);

        using SingleInstance? first = SingleInstance.TryClaim(() => { Interlocked.Increment(ref requests); third.Signal(); }, name);
        for (int i = 0; i < 3; i++)
        {
            Assert.Null(SingleInstance.TryClaim(() => { }, name));
            // Each request is handled before the next is sent, as when someone opens Kiitou repeatedly.
            SpinWait.SpinUntil(() => Volatile.Read(ref requests) > i, TimeSpan.FromSeconds(5));
        }

        Assert.True(third.Wait(TimeSpan.FromSeconds(5)));
        Assert.Equal(3, requests);
    }

    [Fact]
    public void TheLockIsFreeAgainOnceTheRunningCopyEnds()
    {
        string name = UniqueName();
        SingleInstance? first = SingleInstance.TryClaim(() => { }, name);
        Assert.NotNull(first);
        first!.Dispose();
        first.Dispose();

        using SingleInstance? next = SingleInstance.TryClaim(() => { }, name);
        Assert.NotNull(next);
    }

    [Fact]
    public void DifferentNamesDoNotBlockEachOther()
    {
        using SingleInstance? a = SingleInstance.TryClaim(() => { }, UniqueName());
        using SingleInstance? b = SingleInstance.TryClaim(() => { }, UniqueName());

        Assert.NotNull(a);
        Assert.NotNull(b);
    }
}
