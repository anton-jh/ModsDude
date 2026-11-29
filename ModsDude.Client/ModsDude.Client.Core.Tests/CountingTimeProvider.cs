using Microsoft.Extensions.Time.Testing;

namespace ModsDude.Client.Core.Tests;

/// <summary>A <see cref="FakeTimeProvider"/> that also says how many of its timers are waiting to fire.</summary>
internal sealed class CountingTimeProvider : FakeTimeProvider
{
    private readonly Lock _lock = new();
    private readonly HashSet<CountedTimer> _armed = [];


    public CountingTimeProvider()
        : base(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero))
    {
    }


    public int PendingTimers
    {
        get
        {
            lock (_lock)
            {
                return _armed.Count;
            }
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new CountedTimer(this);

        timer.Arm(dueTime, period);
        timer.Inner = base.CreateTimer(
            x =>
            {
                timer.Fired();
                callback(x);
            },
            state,
            dueTime,
            period);

        return timer;
    }


    private void SetArmed(CountedTimer timer, bool armed)
    {
        lock (_lock)
        {
            if (armed)
            {
                _armed.Add(timer);
            }
            else
            {
                _armed.Remove(timer);
            }
        }
    }


    private sealed class CountedTimer(CountingTimeProvider owner) : ITimer
    {
        private TimeSpan _period = Timeout.InfiniteTimeSpan;

        public ITimer? Inner { get; set; }

        public void Arm(TimeSpan dueTime, TimeSpan period)
        {
            _period = period;
            owner.SetArmed(this, dueTime != Timeout.InfiniteTimeSpan);
        }

        public void Fired()
        {
            if (_period == Timeout.InfiniteTimeSpan || _period == TimeSpan.Zero)
            {
                owner.SetArmed(this, false);
            }
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Arm(dueTime, period);

            return Inner!.Change(dueTime, period);
        }

        public void Dispose()
        {
            owner.SetArmed(this, false);
            Inner?.Dispose();
        }

        public async ValueTask DisposeAsync()
        {
            owner.SetArmed(this, false);

            if (Inner is not null)
            {
                await Inner.DisposeAsync();
            }
        }
    }
}
