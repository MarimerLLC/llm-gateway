namespace LlmGateway;

/// <summary>Counts requests in progress, per user and overall. A request over a limit is refused, not queued.</summary>
public sealed class Limiter
{
    private readonly Lock _lock = new();
    private readonly Dictionary<long, int> _byUser = [];
    private int _total;

    /// <summary>A place to hold until the request ends, or null when a limit is reached. A limit of 0 is no limit.</summary>
    public IDisposable? TryEnter(long userId, int userLimit, int totalLimit)
    {
        lock (_lock)
        {
            var current = _byUser.GetValueOrDefault(userId);
            if ((userLimit > 0 && current >= userLimit) || (totalLimit > 0 && _total >= totalLimit))
                return null;
            _byUser[userId] = current + 1;
            _total++;
            return new Place(this, userId);
        }
    }

    private void Leave(long userId)
    {
        lock (_lock)
        {
            _total--;
            if (--_byUser[userId] == 0)
                _byUser.Remove(userId);
        }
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
