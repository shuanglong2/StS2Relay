namespace StS2Relay.Gateway;

public sealed class ImpairmentSettings
{
    public int LossPercent { get; set; }
    public int DelayMilliseconds { get; set; }
    public int JitterMilliseconds { get; set; }
    public int RateKilobytesPerSecond { get; set; }
    public int ReorderPercent { get; set; }
    public bool Disconnected { get; set; }

    public ImpairmentSettings Clone() => new()
    {
        LossPercent = LossPercent,
        DelayMilliseconds = DelayMilliseconds,
        JitterMilliseconds = JitterMilliseconds,
        RateKilobytesPerSecond = RateKilobytesPerSecond,
        ReorderPercent = ReorderPercent,
        Disconnected = Disconnected
    };

    public void Clamp()
    {
        LossPercent = Math.Clamp(LossPercent, 0, 100);
        DelayMilliseconds = Math.Clamp(DelayMilliseconds, 0, 60_000);
        JitterMilliseconds = Math.Clamp(JitterMilliseconds, 0, 60_000);
        RateKilobytesPerSecond = Math.Clamp(RateKilobytesPerSecond, 0, 1_000_000);
        ReorderPercent = Math.Clamp(ReorderPercent, 0, 100);
    }

    public override string ToString() =>
        $"loss={LossPercent}% delay={DelayMilliseconds}ms jitter={JitterMilliseconds}ms rate={(RateKilobytesPerSecond <= 0 ? "unlimited" : RateKilobytesPerSecond + "KB/s")} reorder={ReorderPercent}% link={(Disconnected ? "down" : "up")}";
}

public sealed class ImpairmentEngine
{
    private readonly object _gate = new();
    private readonly Random _random = new();
    private readonly ImpairmentSettings _settings;
    private double _tokens;
    private DateTime _lastRefillUtc = DateTime.UtcNow;

    public ImpairmentEngine(ImpairmentSettings settings)
    {
        _settings = settings.Clone();
        _settings.Clamp();
        _tokens = BytesPerSecond;
    }

    public ImpairmentSettings Snapshot()
    {
        lock (_gate)
        {
            return _settings.Clone();
        }
    }

    public void Apply(Action<ImpairmentSettings> mutate)
    {
        lock (_gate)
        {
            mutate(_settings);
            _settings.Clamp();
            _tokens = Math.Min(_tokens, Math.Max(BytesPerSecond, 1));
        }
    }

    public bool IsDisconnected
    {
        get
        {
            lock (_gate)
            {
                return _settings.Disconnected;
            }
        }
    }

    public bool ShouldDropUdp()
    {
        lock (_gate)
        {
            return _settings.Disconnected || Hit(_settings.LossPercent);
        }
    }

    public TimeSpan NextTcpDelay()
    {
        lock (_gate)
        {
            int delay = _settings.DelayMilliseconds;
            if (_settings.JitterMilliseconds > 0)
            {
                delay += _random.Next(0, _settings.JitterMilliseconds + 1);
            }

            if (Hit(_settings.LossPercent))
            {
                delay += Math.Max(200, _settings.DelayMilliseconds * 2 + 150);
            }

            return TimeSpan.FromMilliseconds(Math.Max(0, delay));
        }
    }

    public TimeSpan NextDelay(bool allowReorder)
    {
        lock (_gate)
        {
            int delay = _settings.DelayMilliseconds;
            if (_settings.JitterMilliseconds > 0)
            {
                delay += _random.Next(0, _settings.JitterMilliseconds + 1);
            }

            if (allowReorder && Hit(_settings.ReorderPercent))
            {
                delay += Math.Max(20, _settings.DelayMilliseconds + _settings.JitterMilliseconds + 40);
            }

            return TimeSpan.FromMilliseconds(Math.Max(0, delay));
        }
    }

    public async Task WaitRateAsync(int bytes, CancellationToken cancellationToken)
    {
        if (bytes <= 0)
        {
            return;
        }

        while (true)
        {
            TimeSpan wait;
            lock (_gate)
            {
                int rate = _settings.RateKilobytesPerSecond;
                if (rate <= 0)
                {
                    return;
                }

                RefillLocked(bytes);
                if (_tokens >= bytes)
                {
                    _tokens -= bytes;
                    return;
                }

                double missing = bytes - _tokens;
                wait = TimeSpan.FromSeconds(missing / Math.Max(1.0, BytesPerSecond));
            }

            if (wait < TimeSpan.FromMilliseconds(1))
            {
                wait = TimeSpan.FromMilliseconds(1);
            }

            await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
        }
    }

    private double BytesPerSecond => Math.Max(0L, _settings.RateKilobytesPerSecond) * 1024.0;

    private void RefillLocked(int requiredBytes = 1)
    {
        DateTime now = DateTime.UtcNow;
        double elapsed = Math.Max(0.0, (now - _lastRefillUtc).TotalSeconds);
        _lastRefillUtc = now;
        double rate = Math.Max(BytesPerSecond, 1.0);
        double capacity = Math.Max(rate, requiredBytes);
        _tokens = Math.Min(capacity, _tokens + elapsed * rate);
    }

    private bool Hit(int percent) => percent > 0 && _random.Next(100) < percent;
}
