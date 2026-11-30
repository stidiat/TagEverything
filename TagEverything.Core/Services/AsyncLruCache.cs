namespace TagEverything.Core.Services;

/// <summary>Bounded LRU with one shared load per key; cancelling a waiter does not cancel other readers.</summary>
public sealed class AsyncLruCache<TKey, TValue>(int capacity, long byteLimit, Func<TKey, TValue, long> measure, int maxPending = 64) where TKey : notnull
{
    private sealed record Entry(TKey Key, TValue Value, long Bytes);
    private sealed class Flight(int generation)
    {
        public readonly TaskCompletionSource<TValue> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly CancellationTokenSource Stop = new();
        public readonly int Generation = generation;
        public int Waiters;
        public bool Abandoned;
        public void Cancel() { try { Stop.Cancel(); } catch (ObjectDisposedException) { } }
    }
    private readonly object _sync = new();
    private readonly Dictionary<TKey, LinkedListNode<Entry>> _entries = new();
    private readonly LinkedList<Entry> _lru = new();
    private readonly Dictionary<TKey, Flight> _loads = new();
    private long _bytes;
    private int _generation;
    public int Count { get { lock (_sync) return _entries.Count; } }
    public long Bytes { get { lock (_sync) return _bytes; } }
    public int PendingCount { get { lock (_sync) return _loads.Count; } }

    public void Clear()
    {
        Flight[] flights;
        lock (_sync)
        {
            _generation++; _entries.Clear(); _lru.Clear(); _bytes = 0;
            flights = _loads.Values.ToArray();
            foreach (var flight in flights) { flight.Abandoned = true; flight.Completion.TrySetCanceled(); }
            _loads.Clear();
        }
        foreach (var flight in flights) flight.Cancel();
    }

    public Task<TValue> GetAsync(TKey key, Func<Task<TValue>> load, CancellationToken token = default) => GetAsync(key, _ => load(), token);

    public async Task<TValue> GetAsync(TKey key, Func<CancellationToken, Task<TValue>> load, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Flight pending;
        bool start;
        lock (_sync)
        {
            if (_entries.TryGetValue(key, out var entry))
            {
                _lru.Remove(entry); _lru.AddFirst(entry);
                return entry.Value.Value;
            }
            start = !_loads.TryGetValue(key, out pending!);
            if (start)
            {
                if (_loads.Count >= maxPending) throw new OperationCanceledException("加载队列已满，请稍后重试。");
                _loads[key] = pending = new(_generation);
            }
            pending.Waiters++;
        }
        if (start) _ = PopulateAsync(key, load, pending);
        try { return await pending.Completion.Task.WaitAsync(token).ConfigureAwait(false); }
        finally
        {
            var cancel = false;
            lock (_sync)
            {
                pending.Waiters--;
                if (pending.Waiters == 0 && !pending.Completion.Task.IsCompleted)
                {
                    RemoveLoad(key, pending);
                    pending.Abandoned = true;
                    cancel = true;
                    pending.Completion.TrySetCanceled();
                }
            }
            if (cancel) pending.Cancel();
        }
    }

    private async Task PopulateAsync(TKey key, Func<CancellationToken, Task<TValue>> load, Flight pending)
    {
        try
        {
            var value = await load(pending.Stop.Token).ConfigureAwait(false);
            var bytes = Math.Max(0, measure(key, value));
            lock (_sync)
            {
                if (!pending.Abandoned && pending.Generation == _generation && capacity > 0 && bytes <= byteLimit)
                {
                    while (_entries.Count >= capacity || _bytes + bytes > byteLimit)
                    {
                        var last = _lru.Last!;
                        _bytes -= last.Value.Bytes; _entries.Remove(last.Value.Key); _lru.RemoveLast();
                    }
                    _entries[key] = _lru.AddFirst(new Entry(key, value, bytes));
                    _bytes += bytes;
                }
                RemoveLoad(key, pending);
            }
            pending.Completion.TrySetResult(value);
        }
        catch (OperationCanceledException) { lock (_sync) RemoveLoad(key, pending); pending.Completion.TrySetCanceled(); }
        catch (Exception ex)
        {
            lock (_sync) RemoveLoad(key, pending);
            pending.Completion.TrySetException(ex);
            _ = pending.Completion.Task.Exception;
        }
        finally { lock (_sync) pending.Stop.Dispose(); }
    }

    private void RemoveLoad(TKey key, Flight pending)
    {
        if (_loads.TryGetValue(key, out var current) && ReferenceEquals(current, pending)) _loads.Remove(key);
    }
}
