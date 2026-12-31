namespace LlmGateway;

/// <summary>
/// Counts requests in progress, per user and overall. A request over a limit waits a while for a place.
/// Users take turns: a free place goes to whoever has gone longest without getting one.
/// </summary>
public sealed class Limiter(TimeProvider time)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<long, int> _byUser = [];
    private readonly Dictionary<long, long> _lastTurn = [];
    private readonly List<Waiter> _waiting = [];   // in order of arrival
    private int _total;
    private long _turns;

    /// <summary>A place to hold until the request ends, or null when none came free in time, and how long that took. A limit of 0 is no limit.</summary>
    /// <returns><c>Waited</c> is null for a request that got its place, or its refusal, at once.</returns>
    /// <param name="maxWait">How long to wait; zero refuses at once.</param>
    /// <param name="maxWaiting">How many of one user's requests may wait; any more are refused at once.</param>
    public async Task<(IDisposable? Place, TimeSpan? Waited)> EnterAsync(long userId, int userLimit, int totalLimit, TimeSpan maxWait, int maxWaiting, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var waiter = new Waiter(userId, userLimit, totalLimit);
        lock (_lock)
        {
            // Nobody who could go now is ever left waiting, so this can't overtake them.
            if (HasRoom(waiter))
                return (Take(userId), null);
            if (maxWait <= TimeSpan.Zero || _waiting.Count(w => w.UserId == userId) >= maxWaiting)
                return (null, null);
            _waiting.Add(waiter);
        }
        var start = time.GetTimestamp();
        try
        {
            await waiter.Place.Task.WaitAsync(maxWait, time, cancellationToken);
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            lock (_lock)
            {
                if (_waiting.Remove(waiter))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return (null, time.GetElapsedTime(start));
                }
            }
            // Its turn came at the same moment, so it holds a place that must be used or given back.
        }
        return (await waiter.Place.Task, time.GetElapsedTime(start));
    }

    private bool HasRoom(Waiter w) =>
        (w.UserLimit <= 0 || _byUser.GetValueOrDefault(w.UserId) < w.UserLimit) && (w.TotalLimit <= 0 || _total < w.TotalLimit);

    private Place Take(long userId)
    {
        _byUser[userId] = _byUser.GetValueOrDefault(userId) + 1;
        _total++;
        _lastTurn[userId] = ++_turns;
        return new Place(this, userId);
    }

    private void Leave(long userId)
    {
        lock (_lock)
        {
            _total--;
            if (--_byUser[userId] == 0)
                _byUser.Remove(userId);
            // MinBy keeps the first of equals, so one user's requests go in order of arrival.
            while (_waiting.Where(HasRoom).MinBy(w => _lastTurn.GetValueOrDefault(w.UserId)) is { } next)
            {
                _waiting.Remove(next);
                next.Place.SetResult(Take(next.UserId));
            }
        }
    }

    private sealed class Waiter(long userId, int userLimit, int totalLimit)
    {
        public long UserId => userId;

        public int UserLimit => userLimit;

        public int TotalLimit => totalLimit;

        // Without this option, the waiting request would run inside the lock.
        public TaskCompletionSource<Place> Place { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Place(Limiter limiter, long userId) : IDisposable
    {
        private int _left;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _left, 1) == 0)
                limiter.Leave(userId);
        }
    }
}
