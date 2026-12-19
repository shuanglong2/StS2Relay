using System.Buffers.Binary;

namespace StS2Relay.Common;

public enum ReliableDatagramKind : byte
{
    Unreliable = 1,
    Data = 2,
    Ack = 3
}

public sealed class ReliableUdpEngine
{
    private readonly object _sync = new();
    private readonly Dictionary<uint, PendingReliable> _unacked = new();
    private readonly Dictionary<uint, byte[]> _received = new();
    private uint _nextSendSeq = 1;
    private uint _nextDeliverSeq = 1;
    private uint _lastAck;
    private uint _sackBits;
    private DateTime _lastReceiveUtc = DateTime.UtcNow;
    private DateTime _lastSendUtc = DateTime.UtcNow;

    public DateTime LastReceiveUtc
    {
        get
        {
            lock (_sync)
            {
                return _lastReceiveUtc;
            }
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _unacked.Clear();
            _received.Clear();
            _nextSendSeq = 1;
            _nextDeliverSeq = 1;
            _lastAck = 0;
            _sackBits = 0;
            _lastReceiveUtc = DateTime.UtcNow;
            _lastSendUtc = DateTime.UtcNow;
        }
    }

    public bool HasUnacked
    {
        get
        {
            lock (_sync)
            {
                return _unacked.Count > 0;
            }
        }
    }

    public IReadOnlyList<byte[]> DrainUnackedPayloads()
    {
        lock (_sync)
        {
            return _unacked.OrderBy(pair => pair.Key).Select(pair => pair.Value.Payload).ToList();
        }
    }

    public byte[] WrapUnreliable(ReadOnlySpan<byte> payload) =>
        Build(ReliableDatagramKind.Unreliable, 0, payload);

    public byte[] WrapReliable(ReadOnlySpan<byte> payload)
    {
        lock (_sync)
        {
            uint seq = _nextSendSeq++;
            byte[] datagram = Build(ReliableDatagramKind.Data, seq, payload);
            _unacked[seq] = new PendingReliable(datagram, payload.ToArray(), DateTime.UtcNow);
            _lastSendUtc = DateTime.UtcNow;
            return datagram;
        }
    }

    public List<byte[]> CollectRetransmits(DateTime utcNow)
    {
        List<byte[]> packets = new();
        lock (_sync)
        {
            foreach (PendingReliable pending in _unacked.Values)
            {
                if ((utcNow - pending.LastSentUtc).TotalMilliseconds >= RelayConstants.ReliableRetryMilliseconds)
                {
                    pending.LastSentUtc = utcNow;
                    packets.Add(pending.Datagram);
                }
            }
        }

        return packets;
    }

    public byte[]? BuildAck()
    {
        lock (_sync)
        {
            if (_lastAck == 0 && _sackBits == 0)
            {
                return null;
            }

            return Build(ReliableDatagramKind.Ack, 0, ReadOnlySpan<byte>.Empty);
        }
    }

    public List<byte[]> Receive(ReadOnlySpan<byte> datagram)
    {
        List<byte[]> delivered = new();
        if (datagram.Length < 13)
        {
            return delivered;
        }

        ReliableDatagramKind kind = (ReliableDatagramKind)datagram[0];
        uint seq = BinaryPrimitives.ReadUInt32BigEndian(datagram.Slice(1, 4));
        uint ack = BinaryPrimitives.ReadUInt32BigEndian(datagram.Slice(5, 4));
        uint sack = BinaryPrimitives.ReadUInt32BigEndian(datagram.Slice(9, 4));
        ReadOnlySpan<byte> payload = datagram[13..];

        lock (_sync)
        {
            _lastReceiveUtc = DateTime.UtcNow;
            ApplyAckLocked(ack, sack);

            if (kind == ReliableDatagramKind.Unreliable)
            {
                delivered.Add(payload.ToArray());
                return delivered;
            }

            if (kind != ReliableDatagramKind.Data || seq == 0)
            {
                return delivered;
            }

            if (seq < _nextDeliverSeq || _received.ContainsKey(seq))
            {
                return delivered;
            }

            _received[seq] = payload.ToArray();
            RefreshAckLocked();
            while (_received.Remove(_nextDeliverSeq, out byte[]? ready))
            {
                delivered.Add(ready);
                _nextDeliverSeq++;
            }

            RefreshAckLocked();
        }

        return delivered;
    }

    private void ApplyAckLocked(uint ack, uint sack)
    {
        if (ack > 0)
        {
            List<uint> done = _unacked.Keys.Where(seq => seq <= ack).ToList();
            foreach (uint seq in done)
            {
                _unacked.Remove(seq);
            }
        }

        for (int bit = 0; bit < 32; bit++)
        {
            if ((sack & (1u << bit)) == 0)
            {
                continue;
            }

            _unacked.Remove(ack + 1 + (uint)bit);
        }
    }

    private void RefreshAckLocked()
    {
        _lastAck = _nextDeliverSeq - 1;
        _sackBits = 0;
        for (int bit = 0; bit < 32; bit++)
        {
            uint seq = _nextDeliverSeq + (uint)bit;
            if (_received.ContainsKey(seq))
            {
                _sackBits |= 1u << bit;
            }
        }
    }

    private byte[] Build(ReliableDatagramKind kind, uint seq, ReadOnlySpan<byte> payload)
    {
        byte[] datagram = new byte[13 + payload.Length];
        datagram[0] = (byte)kind;
        BinaryPrimitives.WriteUInt32BigEndian(datagram.AsSpan(1, 4), seq);
        lock (_sync)
        {
            BinaryPrimitives.WriteUInt32BigEndian(datagram.AsSpan(5, 4), _lastAck);
            BinaryPrimitives.WriteUInt32BigEndian(datagram.AsSpan(9, 4), _sackBits);
        }

        payload.CopyTo(datagram.AsSpan(13));
        return datagram;
    }

    private sealed class PendingReliable
    {
        public PendingReliable(byte[] datagram, byte[] payload, DateTime lastSentUtc)
        {
            Datagram = datagram;
            Payload = payload;
            LastSentUtc = lastSentUtc;
        }

        public byte[] Datagram { get; }
        public byte[] Payload { get; }
        public DateTime LastSentUtc { get; set; }
    }
}
