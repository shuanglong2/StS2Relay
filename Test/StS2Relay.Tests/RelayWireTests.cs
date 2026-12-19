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

    [Fact]
    public void ReliableHopRoundTripKeepsTokenGenerationAndBody()
    {
        byte[] token = RelayWire.NewToken(RelayWire.TokenBytes);
        byte[] hop = [2, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 9];
        byte[] packet = RelayWire.ReliableHop(token, 7, hop);

        Assert.True(RelayWire.TryParse(packet, out RelayPacket parsed));
        Assert.Equal(RelayPacketType.ReliableHop, parsed.Type);
        Assert.True(RelayWire.TryReadReliableHop(parsed.Payload, out byte[] parsedToken, out uint generation, out byte[] body));
        Assert.Equal(token, parsedToken);
        Assert.Equal(7u, generation);
        Assert.Equal(hop, body);
    }
}
