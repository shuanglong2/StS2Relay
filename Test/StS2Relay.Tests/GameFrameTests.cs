using StS2Relay.Common;
using Xunit;

namespace StS2Relay.Tests;

public sealed class GameFrameTests
{
    [Fact]
    public void RoundTripKeepsPeersAndPayload()
    {
        byte[] token = RelayWire.NewToken(RelayConstants.TokenBytes);
        GameFrame frame = new(token, 22, GameFrame.HostPeerId, 0, 1, 7, [1, 2, 3]);
        byte[] encoded = GameFrameWire.Encode(frame);
        Assert.True(GameFrameWire.TryDecode(encoded, out GameFrame parsed));
        Assert.Equal(token, parsed.SessionToken);
        Assert.Equal(22UL, parsed.FromPeerId);
        Assert.Equal(GameFrame.HostPeerId, parsed.ToPeerId);
        Assert.Equal(7U, parsed.Sequence);
        Assert.Equal(new byte[] { 1, 2, 3 }, parsed.Payload);
        Assert.True(RelayWire.TryParse(encoded, out RelayPacket packet));
        Assert.Equal(RelayPacketType.GameFrame, packet.Type);
    }

    [Fact]
    public void SupportsLargeRejoinPayloadOverSixtyKilobytes()
    {
        byte[] token = RelayWire.NewToken(RelayConstants.TokenBytes);
        byte[] large = new byte[120_000];
        large[0] = 0x5A;
        large[^1] = 0xA5;
        GameFrame frame = new(token, 1, 22, 0, 2, 11, large);
        byte[] encoded = GameFrameWire.Encode(frame);
        Assert.True(GameFrameWire.TryDecode(encoded, out GameFrame parsed));
        Assert.Equal(120_000, parsed.Payload.Length);
        Assert.Equal(0x5A, parsed.Payload[0]);
        Assert.Equal(0xA5, parsed.Payload[^1]);
    }
}
