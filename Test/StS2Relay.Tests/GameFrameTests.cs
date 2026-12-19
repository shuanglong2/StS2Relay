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
}
