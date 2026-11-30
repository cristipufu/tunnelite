using Tunnelite.Sdk;

namespace Tunnelite.Client;

internal sealed class LoggedRequest
{
    public long Id { get; init; }
    public DateTimeOffset At { get; init; }
    public required HttpExchange Exchange { get; init; }
}

/// <summary>Newest exchanges stay. The relay never sees this log.</summary>
internal sealed class RequestLog
{
    internal const int Limit = 100;
    private readonly object _gate = new();
    private readonly Queue<LoggedRequest> _items = new();
    private long _nextId;

    internal void Add(HttpExchange exchange)
    {
        var item = new LoggedRequest { Id = Interlocked.Increment(ref _nextId), At = DateTimeOffset.Now, Exchange = exchange };
        lock (_gate)
        {
            _items.Enqueue(item);
            while (_items.Count > Limit) _items.Dequeue();
        }
    }

    internal LoggedRequest[] Snapshot()
    {
        lock (_gate) return _items.ToArray();
    }

    internal bool TryGet(long id, out LoggedRequest? request)
    {
        lock (_gate)
        {
            foreach (var item in _items)
            {
                if (item.Id != id) continue;
                request = item;
                return true;
            }
        }
        request = null;
        return false;
    }
}
