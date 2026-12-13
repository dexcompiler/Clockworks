using Clockworks.Instrumentation;

namespace Clockworks;

/// <summary>
/// A deterministic <see cref="TimeProvider"/> suitable for simulations.
///
/// Design:
/// - Wall time (<see cref="GetUtcNow"/>) is controllable and may move backwards via <see cref="SetUtcNow"/>.
/// - Scheduler time (timers) is monotonic and only advances via <see cref="Advance"/>.
/// - Periodic timers default to coalescing on large time jumps.
/// </summary>
public sealed class SimulatedTimeProvider : TimeProvider
{
    private readonly Lock _gate = new();

    private DateTimeOffset _utcNow;
    private readonly TimeZoneInfo _localTimeZone;

    private long _schedulerTicks;

    private long _nextId;

    // Each entry carries the timer's schedule version and an immutable (due, id) priority, so the heap order always
    // holds. Change supersedes a timer's entry and Dispose abandons it, leaving the stale entry in place: Advance
    // discards stale entries that reach the head, and the queue is rebuilt from live entries whenever stale ones
    // outnumber them, so it never holds more than about twice the live timers.
    private readonly PriorityQueue<(QueueReference Reference, long Version), (long DueAtTicks, long Id)> _queue = new();

    // Timers whose current entry is in the queue; every other queued entry is stale.
    private int _queued;

    /// <summary>
    /// Gets lightweight counters that can be used to observe scheduling behavior during simulation.
    /// </summary>
    public SimulatedTimeProviderStatistics Statistics { get; } = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="SimulatedTimeProvider"/>.
    /// </summary>
    /// <param name="startTime">Initial wall time; defaults to <see cref="DateTimeOffset.UnixEpoch"/>.</param>
    /// <param name="localTimeZone">Local time zone; defaults to <see cref="TimeZoneInfo.Utc"/>.</param>
    public SimulatedTimeProvider(DateTimeOffset? startTime = null, TimeZoneInfo? localTimeZone = null)
    {
        _utcNow = startTime ?? DateTimeOffset.UnixEpoch;
        _localTimeZone = localTimeZone ?? TimeZoneInfo.Utc;

        _schedulerTicks = 0;
    }

    /// <summary>
    /// Creates a provider starting at the Unix epoch.
    /// </summary>
    public static SimulatedTimeProvider FromEpoch() => new(DateTimeOffset.UnixEpoch);

    /// <summary>
    /// Creates a provider starting at the specified Unix timestamp in milliseconds.
    /// </summary>
    public static SimulatedTimeProvider FromUnixMs(long unixMs) => new(DateTimeOffset.FromUnixTimeMilliseconds(unixMs));

    /// <summary>
    /// Gets the current wall-clock time.
    /// </summary>
    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _utcNow;
        }
    }

    /// <summary>
    /// Gets the configured local time zone.
    /// </summary>
    public override TimeZoneInfo LocalTimeZone => _localTimeZone;

    /// <summary>
    /// Gets the frequency of <see cref="GetTimestamp"/> in ticks per second.
    /// </summary>
    /// <remarks>
    /// Returns <see cref="TimeSpan.TicksPerSecond"/> since scheduler time uses TimeSpan ticks.
    /// </remarks>
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>
    /// Gets the current high-frequency timestamp based on scheduler time.
    /// </summary>
    /// <remarks>
    /// This returns the scheduler time in ticks, which only advances via <see cref="Advance"/>.
    /// Unlike the base implementation which uses the system's high-frequency timer,
    /// this provides deterministic, controllable timestamps for simulation.
    /// </remarks>
    public override long GetTimestamp()
    {
        lock (_gate)
        {
            return _schedulerTicks;
        }
    }

    /// <summary>
    /// Gets the current wall-clock time without advancing scheduler time.
    /// </summary>
    public DateTimeOffset PeekUtcNow()
    {
        lock (_gate)
        {
            return _utcNow;
        }
    }

    /// <summary>
    /// Sets the current wall-clock time.
    /// </summary>
    /// <remarks>
    /// This does not affect scheduler time or timer ordering; timers are driven by scheduler time, which only advances via
    /// <see cref="Advance"/>.
    /// </remarks>
    public void SetUtcNow(DateTimeOffset value)
    {
        lock (_gate)
        {
            _utcNow = value;
        }
    }

    /// <summary>
    /// Sets the current wall-clock time using a Unix millisecond timestamp.
    /// </summary>
    public void SetUnixMs(long unixMs) => SetUtcNow(DateTimeOffset.FromUnixTimeMilliseconds(unixMs));

    /// <summary>
    /// Advances scheduler time and wall time forward by the same amount, firing any due timers.
    /// </summary>
    /// <remarks>
    /// Changing or disposing a timer suppresses a collected occurrence if it happens before this method captures
    /// the callback and state under the scheduler lock. After capture, the occurrence still runs with that callback
    /// and state, even if the change or disposal finishes before the callback starts.
    /// </remarks>
    /// <param name="by">Amount to advance; must be non-negative.</param>
    public void Advance(TimeSpan by)
    {
        if (by < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(by), "Advance must be non-negative.");
        }

        Statistics.RecordAdvance(by);

        List<(ScheduledTimer Timer, long Version)>? due = null;

        lock (_gate)
        {
            _utcNow = _utcNow.Add(by);
            _schedulerTicks += by.Ticks;

            while (_queue.TryPeek(out var entry, out var priority))
            {
                var timer = GetCurrentTimer(entry);
                if (timer is null)
                {
                    _queue.Dequeue();
                    continue;
                }

                if (priority.DueAtTicks > _schedulerTicks)
                {
                    break;
                }

                _queue.Dequeue();
                due ??= [];
                due.Add((timer, entry.Version));

                // Periodic timers: coalesce on jump; schedule next occurrence from "now".
                if (timer.PeriodTicks > 0)
                {
                    _queue.Enqueue(entry, (_schedulerTicks + timer.PeriodTicks, priority.Id));
                    Statistics.RecordPeriodicReschedule(_queue.Count);
                }
                else
                {
                    Unqueue(timer);
                }
            }

            CompactIfMostlyStale();
        }

        if (due is null)
        {
            return;
        }

        // A change or disposal can suppress a collected occurrence until the callback and state are captured under
        // the lock. Invoke the captured callback outside the lock. If it throws, skip the rest of the batch.
        // Its one-shots are already idle, and periodic timers keep their next occurrence.
        foreach (var (timer, version) in due)
        {
            TimerCallback? callback;
            object? state;
            lock (_gate)
            {
                if (timer.IsDisposed || timer.Version != version)
                {
                    continue;
                }

                callback = timer.Callback;
                state = timer.State;
            }

            Statistics.RecordCallbackFired();
            callback!(state);
        }
    }

    /// <summary>
    /// Advances time by the specified number of milliseconds.
    /// </summary>
    public void AdvanceMs(long milliseconds) => Advance(TimeSpan.FromMilliseconds(milliseconds));

    /// <summary>
    /// Creates a timer whose due/period are driven by the simulated scheduler time.
    /// </summary>
    /// <remarks>
    /// A zero due time runs on the next <see cref="Advance"/>, including an advance by zero.
    /// An infinite due time leaves the timer unscheduled until it is armed with <see cref="ITimer.Change"/>.
    /// A one-shot timer can be rearmed with <see cref="ITimer.Change"/> after firing or from its own callback.
    /// The timer retains its callback and state until it is disposed or becomes unreachable.
    /// </remarks>
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);

        if (dueTime < TimeSpan.Zero && dueTime != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(dueTime));
        }

        if (period < TimeSpan.Zero && period != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(period));
        }

        lock (_gate)
        {
            var id = ++_nextId;
            var periodTicks = period == Timeout.InfiniteTimeSpan ? 0 : period.Ticks;

            var timer = new ScheduledTimer(this, id, callback, state, periodTicks);
            Statistics.RecordTimerCreated();
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                Enqueue(timer, _schedulerTicks + dueTime.Ticks);
            }

            return timer;
        }
    }

    // Queues a timer that has no current entry. Callers hold _gate.
    private void Enqueue(ScheduledTimer timer, long dueAtTicks)
    {
        var reference = timer.Reference ??= new QueueReference();
        _queue.Enqueue((reference, timer.Version), (dueAtTicks, timer.Id));
        reference.Timer = timer;
        _queued++;
        Statistics.RecordQueueEnqueue(_queue.Count);
    }

    // The timer's queued entry has been dequeued, superseded or abandoned. Callers hold _gate.
    private void Unqueue(ScheduledTimer timer)
    {
        var reference = timer.Reference;
        if (reference?.Timer is not null)
        {
            reference.Timer = null;
            _queued--;
        }
    }

    // An entry is current only while its timer is queued at the entry's version. Callers hold _gate.
    private static ScheduledTimer? GetCurrentTimer((QueueReference Reference, long Version) entry)
    {
        var timer = entry.Reference.Timer;
        return timer is not null && timer.Version == entry.Version ? timer : null;
    }

    // Rebuilds the queue from its current entries once stale ones outnumber them, in O(n): each stale entry is
    // dropped once, so the rebuilds cost O(1) per change or disposal amortized. Callers hold _gate.
    private void CompactIfMostlyStale()
    {
        if (_queue.Count - _queued <= _queued)
        {
            return;
        }

        var current = new List<((QueueReference Reference, long Version) Entry, (long DueAtTicks, long Id) Priority)>(_queued);
        foreach (var item in _queue.UnorderedItems)
        {
            if (GetCurrentTimer(item.Element) is not null)
            {
                current.Add(item);
            }
        }

        _queue.Clear();
        _queue.EnqueueRange(current);
    }

    // All entries for a timer share this reference. Clearing it when the timer becomes idle or is disposed
    // lets the timer be collected even while stale entries remain. Access is protected by _gate.
    private sealed class QueueReference
    {
        public ScheduledTimer? Timer { get; set; }
    }

    private sealed class ScheduledTimer : ITimer
    {
        private readonly SimulatedTimeProvider _owner;
        private int _disposed;

        public ScheduledTimer(
            SimulatedTimeProvider owner,
            long id,
            TimerCallback callback,
            object? state,
            long periodTicks)
        {
            _owner = owner;
            Id = id;
            Callback = callback;
            State = state;
            PeriodTicks = periodTicks;
        }

        /// <summary>
        /// Gets the unique identifier for this timer.
        /// </summary>
        public long Id { get; }
        /// <summary>
        /// Gets the delegate to invoke when the timer fires, or null once the timer is disposed.
        /// </summary>
        public TimerCallback? Callback { get; private set; }
        /// <summary>
        /// Gets the state object passed to the timer callback, released with <see cref="Callback"/>.
        /// </summary>
        public object? State { get; private set; }

        /// <summary>
        /// Gets or sets the shared queue reference, allocated when the timer is first scheduled.
        /// </summary>
        public QueueReference? Reference { get; set; }

        /// <summary>
        /// Gets or sets the period of the timer, in scheduler ticks.
        /// </summary>
        public long PeriodTicks { get; set; }

        /// <summary>
        /// Gets the version of the timer's schedule, which <see cref="Change"/> increments. A queued entry with an
        /// older version is stale. Read and written under the owner's lock.
        /// </summary>
        public long Version { get; private set; }

        /// <summary>
        /// Gets a value indicating whether this timer has been disposed.
        /// </summary>
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        /// <summary>
        /// Changes the due time and period of the timer.
        /// </summary>
        /// <remarks>A callback already captured for dispatch still runs with its captured state.</remarks>
        /// <returns>True if the timer was updated, including when disabled; false if it was already disposed.</returns>
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (IsDisposed)
            {
                return false;
            }

            if (dueTime < TimeSpan.Zero && dueTime != Timeout.InfiniteTimeSpan)
            {
                throw new ArgumentOutOfRangeException(nameof(dueTime));
            }

            if (period < TimeSpan.Zero && period != Timeout.InfiniteTimeSpan)
            {
                throw new ArgumentOutOfRangeException(nameof(period));
            }

            lock (_owner._gate)
            {
                if (IsDisposed)
                {
                    return false;
                }

                PeriodTicks = period == Timeout.InfiniteTimeSpan ? 0 : period.Ticks;

                // Invalidate the previous schedule, including any occurrence already collected by Advance.
                _owner.Unqueue(this);
                Version++;
                _owner.Statistics.RecordTimerChange();
                _owner.CompactIfMostlyStale();
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    _owner.Enqueue(this, _owner._schedulerTicks + dueTime.Ticks);
                }

                return true;
            }
        }

        /// <summary>
        /// Disposes the timer and releases its callback and state.
        /// </summary>
        /// <remarks>A callback already captured for dispatch still runs with its captured state.</remarks>
        public void Dispose()
        {
            lock (_owner._gate)
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                Callback = null;
                State = null;
                _owner.Unqueue(this);
                _owner.CompactIfMostlyStale();
            }

            _owner.Statistics.RecordTimerDisposed();
        }

        /// <summary>
        /// Disposes the timer and returns a completed operation.
        /// </summary>
        /// <remarks>A callback already captured for dispatch still runs with its captured state.</remarks>
        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
