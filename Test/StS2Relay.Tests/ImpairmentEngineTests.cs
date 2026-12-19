using StS2Relay.Gateway;
using Xunit;

namespace StS2Relay.Tests;

public sealed class ImpairmentEngineTests
{
    [Fact]
    public void ZeroLossNeverDropsUdp()
    {
        ImpairmentEngine engine = new(new ImpairmentSettings { LossPercent = 0 });
        for (int i = 0; i < 50; i++)
        {
            Assert.False(engine.ShouldDropUdp());
        }
    }

    [Fact]
    public void FullLossAlwaysDropsUdp()
    {
        ImpairmentEngine engine = new(new ImpairmentSettings { LossPercent = 100 });
        Assert.True(engine.ShouldDropUdp());
    }

    [Fact]
    public void DisconnectDropsEvenWithoutLoss()
    {
        ImpairmentEngine engine = new(new ImpairmentSettings { Disconnected = true, LossPercent = 0 });
        Assert.True(engine.ShouldDropUdp());
        Assert.True(engine.IsDisconnected);
    }

    [Fact]
    public void DelayIncludesConfiguredBase()
    {
        ImpairmentEngine engine = new(new ImpairmentSettings { DelayMilliseconds = 120, JitterMilliseconds = 0 });
        Assert.Equal(TimeSpan.FromMilliseconds(120), engine.NextDelay(allowReorder: false));
    }

    [Fact]
    public void TcpLossAddsRetransmissionDelayWithoutDisconnecting()
    {
        ImpairmentEngine engine = new(new ImpairmentSettings
        {
            LossPercent = 100,
            DelayMilliseconds = 50,
            JitterMilliseconds = 0
        });
        TimeSpan tcpDelay = engine.NextTcpDelay();
        Assert.False(engine.IsDisconnected);
        Assert.True(tcpDelay >= TimeSpan.FromMilliseconds(300));
    }

    [Fact]
    public async Task RateLimitHandlesPacketLargerThanBytesPerSecondWithoutDeadlock()
    {
        ImpairmentEngine engine = new(new ImpairmentSettings
        {
            RateKilobytesPerSecond = 20
        });
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(3));
        await engine.WaitRateAsync(25_000, cts.Token);
    }
}
