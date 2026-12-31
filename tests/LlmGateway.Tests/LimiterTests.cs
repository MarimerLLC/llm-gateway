namespace LlmGateway.Tests;

[TestClass]
public sealed class LimiterTests
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

    private readonly Limiter _limiter = new(TimeProvider.System);

    private async Task<IDisposable?> Enter(long user, int userLimit = 0, int total = 1, TimeSpan? wait = null) =>
        (await _limiter.EnterAsync(user, userLimit, total, wait ?? Long, 4, default)).Place;

    [TestMethod]
    public async Task UsersTakeTurns_AndOneUsersRequestsGoInOrder()
    {
        var running = await Enter(1);
        var order = new List<string>();
        async Task Wait(long user, string name)
        {
            using var place = await Enter(user);
            lock (order) order.Add(name);
        }
        // User 1 fills their share of the queue before the others arrive.
        Task[] all = [Wait(1, "1a"), Wait(1, "1b"), Wait(1, "1c"), Wait(1, "1d"), Wait(2, "2a"), Wait(2, "2b"), Wait(3, "3a")];
        Assert.IsNull(await Enter(1));
        running!.Dispose();
        await Task.WhenAll(all).WaitAsync(Long);
        Assert.AreEqual("2a 3a 1a 2b 1b 1c 1d", string.Join(' ', order));
    }

    [TestMethod]
    public async Task SomeoneAtTheirOwnLimitDoesNotHoldUpOthers()
    {
        using var first = await Enter(1, userLimit: 1, total: 2);
        var second = Enter(1, userLimit: 1, total: 2);
        using var other = await Enter(2, userLimit: 1, total: 2).WaitAsync(Long);
        Assert.IsNotNull(other);
        Assert.IsFalse(second.IsCompleted);
        first!.Dispose();
        Assert.IsNotNull(await second.WaitAsync(Long));
    }

    [TestMethod]
    public async Task NoPlaceIsLostOrGivenTwice_WhenTurnsAndTimeoutsCollide()
    {
        var (inside, most, refused) = (0, 0, 0);
        await Task.WhenAll(Enumerable.Range(0, 400).Select(i => Task.Run(async () =>
        {
            using var stop = new CancellationTokenSource(i % 3 == 0 ? i % 20 : 10_000);
            try
            {
                using var place = (await _limiter.EnterAsync(i % 7, 2, 3, TimeSpan.FromMilliseconds(i % 25), 100, stop.Token)).Place;
                if (place is null) { Interlocked.Increment(ref refused); return; }
                var now = Interlocked.Increment(ref inside);
                lock (_limiter) most = Math.Max(most, now);
                await Task.Delay(1);
                Interlocked.Decrement(ref inside);
            }
            catch (OperationCanceledException) { Interlocked.Increment(ref refused); }
        }))).WaitAsync(Long);
        Assert.IsLessThanOrEqualTo(3, most);
        Assert.IsGreaterThan(0, refused);
        // All three places are free again, and only three.
        for (var i = 0; i < 3; i++)
            Assert.IsNotNull(await Enter(100 + i, total: 3, wait: TimeSpan.Zero));
        Assert.IsNull(await Enter(200, total: 3, wait: TimeSpan.Zero));
    }
}
