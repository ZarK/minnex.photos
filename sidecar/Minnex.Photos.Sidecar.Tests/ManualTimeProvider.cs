/// <summary>
/// A manual <see cref="TimeProvider"/> whose clock moves only on <see cref="Advance"/> and fires due timers in order.
/// </summary>
internal sealed class ManualTimeProvider : TimeProvider
{
  private readonly object gate = new();
  private readonly List<ManualTimer> timers = new();
  private DateTimeOffset utcNow;

  public ManualTimeProvider(DateTimeOffset? start = null) =>
      utcNow = start ?? new DateTimeOffset(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);

  public override DateTimeOffset GetUtcNow()
  {
    lock (gate)
    {
      return utcNow;
    }
  }

  public override long TimestampFrequency => TimeSpan.TicksPerSecond;

  public override long GetTimestamp()
  {
    lock (gate)
    {
      return utcNow.UtcTicks;
    }
  }

  /// <summary>Number of non-disposed timers currently scheduled to fire.</summary>
  public int WaitingTimers
  {
    get
    {
      lock (gate)
      {
        return timers.Count(timer => timer.DueAt.HasValue);
      }
    }
  }

  public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
  {
    ArgumentNullException.ThrowIfNull(callback);
    var timer = new ManualTimer(this, callback, state);
    lock (gate)
    {
      timers.Add(timer);
      timer.ScheduleLocked(utcNow, dueTime, period);
    }

    FireDue();
    return timer;
  }

  public void Advance(TimeSpan delta)
  {
    if (delta < TimeSpan.Zero)
    {
      throw new ArgumentOutOfRangeException(nameof(delta), "Clock cannot move backwards.");
    }

    DateTimeOffset target;
    lock (gate)
    {
      target = utcNow + delta;
    }

    while (true)
    {
      ManualTimer? next = null;
      DateTimeOffset nextDue = default;
      lock (gate)
      {
        foreach (var timer in timers)
        {
          if (timer.DueAt is { } due && due <= target && (next is null || due < nextDue))
          {
            next = timer;
            nextDue = due;
          }
        }

        if (next is null)
        {
          utcNow = target;
          return;
        }

        utcNow = nextDue;
        next.AdvanceLocked(nextDue);
      }

      next.Invoke();
    }
  }

  private void FireDue()
  {
    while (true)
    {
      ManualTimer? next = null;
      lock (gate)
      {
        foreach (var timer in timers)
        {
          if (timer.DueAt is { } due && due <= utcNow)
          {
            next = timer;
            next.AdvanceLocked(utcNow);
            break;
          }
        }
      }

      if (next is null)
      {
        return;
      }

      next.Invoke();
    }
  }

  private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
  {
    private TimeSpan period = Timeout.InfiniteTimeSpan;
    private bool disposed;

    public DateTimeOffset? DueAt { get; private set; }

    public void ScheduleLocked(DateTimeOffset now, TimeSpan dueTime, TimeSpan nextPeriod)
    {
      if (disposed)
      {
        return;
      }

      period = nextPeriod;
      DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : now + (dueTime < TimeSpan.Zero ? TimeSpan.Zero : dueTime);
    }

    public void AdvanceLocked(DateTimeOffset firedAt)
    {
      if (disposed || period == Timeout.InfiniteTimeSpan || period <= TimeSpan.Zero)
      {
        DueAt = null;
      }
      else
      {
        DueAt = firedAt + period;
      }
    }

    public void Invoke() => callback(state);

    public bool Change(TimeSpan dueTime, TimeSpan nextPeriod)
    {
      lock (owner.gate)
      {
        if (disposed)
        {
          return false;
        }

        ScheduleLocked(owner.utcNow, dueTime, nextPeriod);
      }

      owner.FireDue();
      return true;
    }

    public void Dispose()
    {
      lock (owner.gate)
      {
        disposed = true;
        DueAt = null;
        owner.timers.Remove(this);
      }
    }

    public ValueTask DisposeAsync()
    {
      Dispose();
      return ValueTask.CompletedTask;
    }
  }
}
