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
