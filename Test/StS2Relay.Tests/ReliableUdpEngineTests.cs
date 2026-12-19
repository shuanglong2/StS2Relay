using StS2Relay.Common;
using Xunit;

namespace StS2Relay.Tests;

public sealed class ReliableUdpEngineTests
{
    [Fact]
    public void UnreliablePayloadIsDeliveredImmediately()
    {
        ReliableUdpEngine sender = new();
        ReliableUdpEngine receiver = new();
        byte[] datagram = sender.WrapUnreliable([9, 8, 7]);
        List<byte[]> delivered = receiver.Receive(datagram);
        Assert.Single(delivered);
        Assert.Equal(new byte[] { 9, 8, 7 }, delivered[0]);
    }

    [Fact]
    public void ReliablePayloadsAreOrderedAfterLossAndReorder()
    {
        ReliableUdpEngine sender = new();
        ReliableUdpEngine receiver = new();
        byte[] first = sender.WrapReliable([1]);
        byte[] second = sender.WrapReliable([2]);
        byte[] third = sender.WrapReliable([3]);

        Assert.Empty(receiver.Receive(third));
        Assert.Empty(receiver.Receive(second));
        List<byte[]> delivered = receiver.Receive(first);
        Assert.Equal(3, delivered.Count);
        Assert.Equal(new byte[] { 1 }, delivered[0]);
        Assert.Equal(new byte[] { 2 }, delivered[1]);
        Assert.Equal(new byte[] { 3 }, delivered[2]);
    }

    [Fact]
    public void DuplicateReliablePacketsAreIgnored()
    {
        ReliableUdpEngine sender = new();
        ReliableUdpEngine receiver = new();
        byte[] packet = sender.WrapReliable([4, 5]);
        Assert.Single(receiver.Receive(packet));
        Assert.Empty(receiver.Receive(packet));
    }

    [Fact]
    public void AckClearsUnackedWindow()
    {
        ReliableUdpEngine sender = new();
        ReliableUdpEngine receiver = new();
        byte[] packet = sender.WrapReliable([1, 2, 3]);
        Assert.True(sender.HasUnacked);
        receiver.Receive(packet);
        byte[]? ack = receiver.BuildAck();
        Assert.NotNull(ack);
        sender.Receive(ack);
        Assert.False(sender.HasUnacked);
    }

    [Fact]
    public void UnackedPayloadsCanMoveToTcpWithoutLoss()
    {
        ReliableUdpEngine sender = new();
        sender.WrapReliable([1]);
        sender.WrapReliable([2]);
        IReadOnlyList<byte[]> pending = sender.DrainUnackedPayloads();
        Assert.Equal(2, pending.Count);
        Assert.Equal(new byte[] { 1 }, pending[0]);
        Assert.Equal(new byte[] { 2 }, pending[1]);
        Assert.False(sender.HasUnacked);
        Assert.Empty(sender.DrainUnackedPayloads());
    }

    [Fact]
    public void PureAckDoesNotTriggerAckPingPongStorm()
    {
        ReliableUdpEngine sender = new();
        ReliableUdpEngine receiver = new();
        byte[] data = sender.WrapReliable([1, 2]);
        receiver.Receive(data);
        byte[]? firstAck = receiver.BuildAck();
        Assert.NotNull(firstAck);
        Assert.Null(receiver.BuildAck());

        sender.Receive(firstAck);
        Assert.Null(sender.BuildAck());

        // Duplicate data retransmission must still re-trigger an ACK once.
        Assert.Empty(receiver.Receive(data));
        Assert.NotNull(receiver.BuildAck());
        Assert.Null(receiver.BuildAck());
    }

    [Fact]
    public void WindowSupportsLargeChunkBursts()
    {
        ReliableUdpEngine sender = new();
        ReliableUdpEngine receiver = new();
        List<byte[]> packets = new();
        for (byte i = 0; i < 80; i++)
        {
            packets.Add(sender.WrapReliable([i]));
        }

        for (int i = 1; i < packets.Count; i++)
        {
            Assert.Empty(receiver.Receive(packets[i]));
        }

        List<byte[]> delivered = receiver.Receive(packets[0]);
        Assert.Equal(80, delivered.Count);
    }

    [Fact]
    public void RetransmitRepeatsUnackedDatagram()
    {
        ReliableUdpEngine sender = new();
        byte[] original = sender.WrapReliable([7, 7]);
        List<byte[]> retry = sender.CollectRetransmits(DateTime.UtcNow.AddSeconds(1));
        Assert.Single(retry);
        Assert.Equal(original, retry[0]);
    }

    [Fact]
    public void StaleHighAckDoesNotClearFreshWindow()
    {
        ReliableUdpEngine sender = new();
        sender.WrapReliable([1]);
        Assert.True(sender.HasUnacked);

        byte[] staleAck = new byte[13];
        staleAck[0] = 3;
        staleAck[5] = 0;
        staleAck[6] = 0;
        staleAck[7] = 0;
        staleAck[8] = 80;
        sender.Receive(staleAck);
        Assert.True(sender.HasUnacked);
    }

    [Fact]
    public void SackAcknowledgesOutOfOrderPacket()
    {
        ReliableUdpEngine sender = new();
        ReliableUdpEngine receiver = new();
        byte[] first = sender.WrapReliable([1]);
        byte[] second = sender.WrapReliable([2]);
        receiver.Receive(second);
        byte[]? ack = receiver.BuildAck();
        Assert.NotNull(ack);
        sender.Receive(ack);
        Assert.True(sender.HasUnacked);
        receiver.Receive(first);
        sender.Receive(receiver.BuildAck()!);
        Assert.False(sender.HasUnacked);
    }
}
