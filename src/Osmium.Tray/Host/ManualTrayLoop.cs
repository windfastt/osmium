namespace Osmium.Tray.Host;

/// <summary>
/// A tray loop for tests: a single-threaded synchronisation context that runs posted work in order on the thread that
/// pumps it, and a clock that moves only when <see cref="Advance"/> is called, firing the timers that fall due in order.
/// </summary>
internal sealed class ManualTrayLoop : SynchronizationContext, ITrayLoop
{
    private readonly object _lock = new();
    private readonly Queue<(SendOrPostCallback Callback, object? State)> _work = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly List<TimerEntry> _timers = [];
    private int _thread = Environment.CurrentManagedThreadId;
    private long _order;

    public SynchronizationContext Context => this;
    public bool IsLoopThread => Environment.CurrentManagedThreadId == _thread;
    public DateTime Now { get; private set; } = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>Whether <see cref="Quit"/> was called.</summary>
    public bool Quitted { get; private set; }

    public void Quit() => Quitted = true;

    public override void Post(SendOrPostCallback d, object? state)
    {
        lock (_lock) _work.Enqueue((d, state));
        _signal.Release();
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        if (IsLoopThread) { d(state); return; }
        using var done = new ManualResetEventSlim();
        Exception? error = null;
        Post(_ =>
        {
            try { d(state); }
            catch (Exception e) { error = e; }
            finally { done.Set(); }
        }, null);
        if (!done.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The tray loop did not run the work sent to it.");
        if (error is not null) throw new InvalidOperationException("Work sent to the tray loop failed.", error);
    }

    public override SynchronizationContext CreateCopy() => this;

    public void Post(Action action) => Post(_ => action(), null);

    public IDisposable Every(TimeSpan interval, Action tick) => Add(Now + interval, interval, tick);

    public IDisposable After(TimeSpan delay, Action action) => Add(Now + delay, null, action);

    private TimerEntry Add(DateTime due, TimeSpan? interval, Action action)
    {
        var t = new TimerEntry(this) { Due = due, Interval = interval, Action = action, Order = _order++ };
        lock (_lock) _timers.Add(t);
        return t;
    }

    /// <summary>Runs every piece of work posted so far (and what it posts) on the calling thread, which becomes the
    /// loop's thread.</summary>
    public void Pump()
    {
        _thread = Environment.CurrentManagedThreadId;
        var before = Current;
        SetSynchronizationContext(this);
        try
        {
            while (true)
            {
                (SendOrPostCallback Callback, object? State) item;
                lock (_lock)
                {
                    if (_work.Count == 0) break;
                    item = _work.Dequeue();
                }
                item.Callback(item.State);
            }
        }
        finally { SetSynchronizationContext(before); }
    }

    /// <summary>Moves the clock forward by <paramref name="by"/>, firing each timer that falls due in time order and
    /// pumping the posted work after each.</summary>
    public void Advance(TimeSpan by)
    {
        var end = Now + by;
        Pump();
        while (true)
        {
            TimerEntry? next;
            lock (_lock) next = _timers.Where(t => t.Due <= end).OrderBy(t => t.Due).ThenBy(t => t.Order).FirstOrDefault();
            if (next is null) break;
            Now = next.Due;
            if (next.Interval is { } every) next.Due += every;
            else lock (_lock) _timers.Remove(next);
            var before = Current;
            _thread = Environment.CurrentManagedThreadId;
            SetSynchronizationContext(this);
            try { next.Action(); }
            finally { SetSynchronizationContext(before); }
            Pump();
        }
        Now = end;
        Pump();
    }

    /// <summary>Pumps (also work that other threads post) until <paramref name="done"/> holds or
    /// <paramref name="timeout"/> of real time passed; false on the timeout.</summary>
    public bool PumpUntil(Func<bool> done, TimeSpan? timeout = null)
    {
        var limit = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (true)
        {
            Pump();
            if (done()) return true;
            var left = limit - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) return false;
            _signal.Wait(left < TimeSpan.FromMilliseconds(50) ? left : TimeSpan.FromMilliseconds(50));
        }
    }

    /// <summary>Starts <paramref name="work"/> on the loop and pumps until it completes; its result.</summary>
    public T Run<T>(Func<Task<T>> work, TimeSpan? timeout = null)
    {
        Task<T>? task = null;
        Post(() => task = work());
        if (!PumpUntil(() => task is { IsCompleted: true }, timeout)) throw new TimeoutException("The work did not complete on the tray loop.");
        return task!.GetAwaiter().GetResult();
    }

    /// <summary>Starts <paramref name="work"/> on the loop and pumps until it completes.</summary>
    public void Run(Func<Task> work, TimeSpan? timeout = null) => Run(async () => { await work(); return true; }, timeout);

    private sealed class TimerEntry(ManualTrayLoop loop) : IDisposable
    {
        public DateTime Due;
        public TimeSpan? Interval;
        public required Action Action;
        public long Order;

        public void Dispose() { lock (loop._lock) loop._timers.Remove(this); }
    }
}
