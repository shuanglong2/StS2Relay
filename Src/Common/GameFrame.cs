using System.Buffers.Binary;

namespace StS2Relay.Common;

public enum RelayDataMode : byte
{
    Udp = 1,
    Tcp = 2
}

public readonly record struct GameFrame(
    byte[] SessionToken,
    ulong FromPeerId,
    ulong ToPeerId,
    byte Channel,
    byte Mode,
    uint Sequence,
    byte[] Payload)
{
    public const ulong HostPeerId = 1;
    public const ulong BroadcastPeerId = ulong.MaxValue;
}

public static class GameFrameWire
{
    public const int HeaderBytes = RelayWire.HeaderBytes + 1 + RelayConstants.TokenBytes + 8 + 8 + 1 + 1 + 4;

    public static byte[] Encode(GameFrame frame)
    {
        if (frame.SessionToken is not { Length: RelayConstants.TokenBytes })
        {
            throw new ArgumentException("Session token length is invalid.");
        }

        byte[] payloadBytes = frame.Payload ?? Array.Empty<byte>();
        if (payloadBytes.Length > RelayConstants.MaxFramePayloadBytes)
        {
            throw new ArgumentException("Game frame payload is too large.");
        }

        byte[] packet = new byte[HeaderBytes + payloadBytes.Length];
        RelayWire.WriteMagic(packet);
        packet[RelayWire.HeaderBytes] = (byte)RelayPacketType.GameFrame;
        int offset = RelayWire.HeaderBytes + 1;
        frame.SessionToken.CopyTo(packet, offset);
        offset += RelayConstants.TokenBytes;
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(offset, 8), frame.FromPeerId);
        offset += 8;
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(offset, 8), frame.ToPeerId);
        offset += 8;
        packet[offset++] = frame.Channel;
        packet[offset++] = frame.Mode;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(offset, 4), frame.Sequence);
        offset += 4;
        payloadBytes.CopyTo(packet, offset);
        return packet;
    }

    public static bool TryDecode(ReadOnlySpan<byte> packet, out GameFrame frame)
    {
        frame = default;
        if (packet.Length < HeaderBytes ||
            packet.Length - HeaderBytes > RelayConstants.MaxFramePayloadBytes ||
            !RelayWire.HasMagic(packet) ||
            packet[RelayWire.HeaderBytes] != (byte)RelayPacketType.GameFrame)
        {
            return false;
        }

        int offset = RelayWire.HeaderBytes + 1;
        byte[] token = packet.Slice(offset, RelayConstants.TokenBytes).ToArray();
        offset += RelayConstants.TokenBytes;
        ulong from = BinaryPrimitives.ReadUInt64BigEndian(packet.Slice(offset, 8));
        offset += 8;
        ulong to = BinaryPrimitives.ReadUInt64BigEndian(packet.Slice(offset, 8));
        offset += 8;
        byte channel = packet[offset++];
        byte mode = packet[offset++];
        uint sequence = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(offset, 4));
        offset += 4;
        frame = new GameFrame(token, from, to, channel, mode, sequence, packet[offset..].ToArray());
        return true;
    }

    public static byte[] LengthPrefix(ReadOnlySpan<byte> payload)
    {
        byte[] framed = new byte[4 + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(framed.AsSpan(0, 4), payload.Length);
        payload.CopyTo(framed.AsSpan(4));
        return framed;
    }
}
