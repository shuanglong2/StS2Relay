using StS2Relay.Common;
using Xunit;

namespace StS2Relay.Tests;

public sealed class RelayWireTests
{
    [Fact]
    public void ClientDataRoundTripKeepsTokenAndPayload()
    {
        byte[] token = RelayWire.NewToken(RelayWire.TokenBytes);
        byte[] payload = [1, 2, 3, 4, 5];
        byte[] packet = RelayWire.ClientData(token, payload);

        Assert.True(RelayWire.TryParse(packet, out RelayPacket parsed));
        Assert.Equal(RelayPacketType.ClientData, parsed.Type);
        Assert.Equal(token, parsed.Token);
        Assert.Equal(payload, parsed.Payload);
    }

    [Fact]
    public void HostRegisterRoundTripKeepsRoomAndHostTokens()
    {
        byte[] roomToken = RelayWire.NewToken(RelayWire.TokenBytes);
        byte[] hostToken = RelayWire.NewToken(RelayWire.HostTokenBytes);
        byte[] packet = RelayWire.HostRegister(roomToken, hostToken);

        Assert.True(RelayWire.TryParse(packet, out RelayPacket parsed));
        Assert.Equal(RelayPacketType.HostRegister, parsed.Type);
        Assert.Equal(roomToken, parsed.RoomToken);
        Assert.Equal(hostToken, parsed.Payload);
    }

    [Fact]
    public void TokenTextRoundTripUsesUrlSafeAlphabet()
    {
        byte[] token = RelayWire.NewToken(RelayWire.TokenBytes);
        string text = RelayWire.TokenText(token);

        Assert.DoesNotContain('+', text);
        Assert.DoesNotContain('/', text);
        Assert.DoesNotContain('=', text);
        Assert.True(RelayWire.TryParseToken(text, RelayWire.TokenBytes, out byte[] parsed));
        Assert.Equal(token, parsed);
    }

    [Fact]
    public void TryParseRejectsTruncatedPacket()
    {
        Assert.False(RelayWire.TryParse([1, 2, 3], out _));
    }
}
