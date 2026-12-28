namespace GrainWire.Tests.Support;

/// <summary>
/// A clock that moves only when the test says so, with timers that fire, on the test's thread, when it is moved past
/// their due time. Periodic timers are not supported: the code under test arms its timers one shot at a time. Its
/// timestamps count the time <see cref="Advance"/> moved it, and <see cref="AdjustUtc"/> changes only the time of day,
/// as a correction of a machine's clock does. As with a real timer, the callback runs in the execution context the timer was
/// made in.
/// </summary>
public sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
{
    // Far more than the timers any test has due at one moment.
    private const int MostAtOneMoment = 10_000;

    private readonly List<FakeTimer> _timers = [];
    private DateTimeOffset _now = start;
    private long _elapsed;

    public FakeTimeProvider()
        : this(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero))
    {
    }

    /// <summary>How many timers exist: created and not yet disposed.</summary>
    public int Timers
    {
        get
        {
            lock (_timers)
            {
                return _timers.Count;
            }
        }
    }

    /// <summary>When the earliest timer that is armed fires next, or null when none is armed.</summary>
    public DateTimeOffset? NextDue
    {
        get
        {
            lock (_timers)
            {
                DateTimeOffset? next = null;
                foreach (FakeTimer timer in _timers)
                {
                    if (timer.Due is { } due && (next is null || due < next))
                    {
                        next = due;
                    }
                }

                return next;
            }
        }
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_timers)
        {
            return _now;
        }
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp()
    {
        lock (_timers)
        {
            return _elapsed;
        }
    }

    /// <summary>
    /// Sets the time of day forward or back, without any time passing: timestamps stay, and timers still fire when the
    /// time they were armed for has passed.
    /// </summary>
    public void AdjustUtc(TimeSpan by)
    {
        lock (_timers)
        {
            _now += by;
            foreach (FakeTimer timer in _timers)
            {
                timer.Due += by;
            }
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (period != Timeout.InfiniteTimeSpan)
        {
            throw new NotSupportedException("The fake clock has one-shot timers only.");
        }

        FakeTimer timer = new(this, callback, state);
        lock (_timers)
        {
            _timers.Add(timer);
        }

        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Moves the clock forward, and fires every timer that comes due on the way, in the order of their due times.</summary>
    /// <exception cref="InvalidOperationException">
    /// Timers went on firing without the clock moving: a callback arms its timer for the same moment each time. Without this
    /// limit the call would never return.
    /// </exception>
    public void Advance(TimeSpan by)
    {
        int atThisMoment = 0;
        DateTimeOffset target;
        lock (_timers)
        {
            target = _now + by;
        }

        while (true)
        {
            FakeTimer? next = null;
            lock (_timers)
            {
                foreach (FakeTimer timer in _timers)
                {
                    if (timer.Due is { } due && due <= target && (next?.Due is not { } best || due < best))
                    {
                        next = timer;
                    }
                }

                if (next is null)
                {
                    _elapsed += (target - _now).Ticks;
                    _now = target;
                    return;
                }

                // The callback sees the clock at the timer's due time, as a real timer that fires on time would.
                if (next.Due > _now)
                {
                    _elapsed += (next.Due.Value - _now).Ticks;
                    _now = next.Due.Value;
                    atThisMoment = 0;
                }

                if (++atThisMoment > MostAtOneMoment)
                {
                    throw new InvalidOperationException(
                        $"{MostAtOneMoment} timers fired at {_now:O} and one more is due: {next.Name} seems to arm its timer for the same moment again and again.");
                }

                next.Due = null;
            }

            next.Fire();
        }
    }

    private sealed class FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        // Null when the flow was suppressed.
        private readonly ExecutionContext? _context = ExecutionContext.Capture();

        /// <summary>The method it calls.</summary>
        public string Name => $"{callback.Method.DeclaringType?.FullName}.{callback.Method.Name}";

        /// <summary>When it fires next; null while it is not armed. Read and written under the owner's lock.</summary>
        public DateTimeOffset? Due { get; set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._timers)
            {
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;
                return true;
            }
        }

        public void Fire()
        {
            if (_context is null)
            {
                callback(state);
            }
            else
            {
                ExecutionContext.Run(_context, _ => callback(state), null);
            }
        }

        public void Dispose()
        {
            lock (owner._timers)
            {
                Due = null;
                owner._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
