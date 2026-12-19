using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace StS2Relay.Common;

public enum RelayPacketType : byte
{
    ClientData = 1,
    ServerClientData = 2,
    HostRegister = 3,
    HostData = 4,
    ServerHostData = 5,
    ClientHeartbeat = 6,
    ServerClientHeartbeat = 7,
    HostHeartbeat = 8,
    ServerHostClientAlive = 9,
    ClientProbe = 10,
    ServerProbe = 11,
    ControlRequest = 20,
    ControlResponse = 21,
    ControlEvent = 22,
    GameFrame = 30,
    ReliableHop = 31,
    TransportSwitch = 32
}

public readonly record struct RelayPacket(
    RelayPacketType Type,
    byte[] Token,
    byte[] RoomToken,
    uint ClientId,
    byte[] Payload);

public static class RelayWire
{
    public const int TokenBytes = RelayConstants.TokenBytes;
    public const int HostTokenBytes = RelayConstants.HostTokenBytes;
    public const int HeaderBytes = 8;
    public const int HopPrefixBytes = TokenBytes + 4;
    public const int MaxDatagramBytes = 65507;
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("STS2ROP1");

    public static void WriteMagic(byte[] packet) => Magic.CopyTo(packet, 0);

    public static bool HasMagic(ReadOnlySpan<byte> packet) =>
        packet.Length >= HeaderBytes && packet[..HeaderBytes].SequenceEqual(Magic);

    public static byte[] NewToken(int length)
    {
        byte[] value = new byte[length];
        RandomNumberGenerator.Fill(value);
        return value;
    }

    public static string TokenText(byte[] token) =>
        Convert.ToBase64String(token)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    public static bool TryParseToken(string? value, int byteLength, out byte[] token)
    {
        token = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string normalized = value.Trim().Replace('-', '+').Replace('_', '/');
        normalized += new string('=', (4 - normalized.Length % 4) % 4);
        try
        {
            token = Convert.FromBase64String(normalized);
            return token.Length == byteLength;
        }
        catch
        {
            return false;
        }
    }

    public static byte[] ClientData(byte[] token, ReadOnlySpan<byte> payload) =>
        BuildTokenPacket(RelayPacketType.ClientData, token, payload);

    public static byte[] ServerClientData(byte[] token, ReadOnlySpan<byte> payload) =>
        BuildTokenPacket(RelayPacketType.ServerClientData, token, payload);

    public static byte[] ClientHeartbeat(byte[] token) =>
        BuildTokenPacket(RelayPacketType.ClientHeartbeat, token, ReadOnlySpan<byte>.Empty);

    public static byte[] ServerClientHeartbeat(byte[] token) =>
        BuildTokenPacket(RelayPacketType.ServerClientHeartbeat, token, ReadOnlySpan<byte>.Empty);

    public static byte[] HostHeartbeat(byte[] roomToken, byte[] hostToken)
    {
        if (roomToken is not { Length: TokenBytes } || hostToken is not { Length: HostTokenBytes })
        {
            throw new ArgumentException("Invalid room or host token length.");
        }

        byte[] packet = new byte[HeaderBytes + 1 + TokenBytes + HostTokenBytes];
        Magic.CopyTo(packet, 0);
        packet[HeaderBytes] = (byte)RelayPacketType.HostHeartbeat;
        roomToken.CopyTo(packet, HeaderBytes + 1);
        hostToken.CopyTo(packet, HeaderBytes + 1 + TokenBytes);
        return packet;
    }

    public static byte[] HostRegister(byte[] roomToken, byte[] hostToken)
    {
        byte[] packet = HostHeartbeat(roomToken, hostToken);
        packet[HeaderBytes] = (byte)RelayPacketType.HostRegister;
        return packet;
    }

    public static byte[] ReliableHop(byte[] token, uint generation, ReadOnlySpan<byte> hop)
    {
        if (token is not { Length: TokenBytes })
        {
            throw new ArgumentException("Invalid session token length.");
        }

        byte[] packet = new byte[HeaderBytes + 1 + HopPrefixBytes + hop.Length];
        WriteMagic(packet);
        packet[HeaderBytes] = (byte)RelayPacketType.ReliableHop;
        token.CopyTo(packet, HeaderBytes + 1);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(HeaderBytes + 1 + TokenBytes, 4), generation);
        hop.CopyTo(packet.AsSpan(HeaderBytes + 1 + HopPrefixBytes));
        return packet;
    }

    public static bool TryReadReliableHop(
        ReadOnlySpan<byte> payload,
        out byte[] token,
        out uint generation,
        out byte[] hop)
    {
        token = Array.Empty<byte>();
        generation = 0;
        hop = Array.Empty<byte>();
        if (payload.Length >= HopPrefixBytes + 13)
        {
            ReadOnlySpan<byte> body = payload[HopPrefixBytes..];
            if (IsValidHopHeader(body))
            {
                token = payload[..TokenBytes].ToArray();
                generation = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(TokenBytes, 4));
                hop = body.ToArray();
                return true;
            }
        }

        if (IsValidHopHeader(payload))
        {
            hop = payload.ToArray();
            return true;
        }

        return false;
    }

    private static bool IsValidHopHeader(ReadOnlySpan<byte> hop)
    {
        if (hop.Length < 13)
        {
            return false;
        }

        byte kind = hop[0];
        uint seq = BinaryPrimitives.ReadUInt32BigEndian(hop.Slice(1, 4));
        return kind switch
        {
            1 => seq == 0,
            2 => seq != 0,
            3 => seq == 0 && hop.Length == 13,
            _ => false
        };
    }

    public static byte[] HostData(uint clientId, ReadOnlySpan<byte> payload)
    {
        byte[] packet = new byte[HeaderBytes + 1 + 4 + payload.Length];
        Magic.CopyTo(packet, 0);
        packet[HeaderBytes] = (byte)RelayPacketType.HostData;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(HeaderBytes + 1, 4), clientId);
        payload.CopyTo(packet.AsSpan(HeaderBytes + 5));
        return packet;
    }

    public static byte[] ServerHostData(uint clientId, ReadOnlySpan<byte> payload)
    {
        byte[] packet = HostData(clientId, payload);
        packet[HeaderBytes] = (byte)RelayPacketType.ServerHostData;
        return packet;
    }

    public static byte[] ServerHostClientAlive(uint clientId)
    {
        byte[] packet = new byte[HeaderBytes + 1 + 4];
        Magic.CopyTo(packet, 0);
        packet[HeaderBytes] = (byte)RelayPacketType.ServerHostClientAlive;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(HeaderBytes + 1, 4), clientId);
        return packet;
    }

    public static byte[] Probe(RelayPacketType type, ReadOnlySpan<byte> nonce)
    {
        byte[] packet = new byte[HeaderBytes + 1 + nonce.Length];
        Magic.CopyTo(packet, 0);
        packet[HeaderBytes] = (byte)type;
        nonce.CopyTo(packet.AsSpan(HeaderBytes + 1));
        return packet;
    }

    public static byte[] ControlRequest(uint requestId, string json) =>
        BuildControlPacket(RelayPacketType.ControlRequest, requestId, json);

    public static byte[] ControlResponse(uint requestId, string json) =>
        BuildControlPacket(RelayPacketType.ControlResponse, requestId, json);

    public static byte[] ControlEvent(string json) =>
        BuildControlPacket(RelayPacketType.ControlEvent, 0, json);

    public static bool TryParse(ReadOnlySpan<byte> packet, out RelayPacket parsed)
    {
        parsed = default;
        if (packet.Length < HeaderBytes + 1 || !packet[..HeaderBytes].SequenceEqual(Magic))
        {
            return false;
        }

        RelayPacketType type = (RelayPacketType)packet[HeaderBytes];
        int offset = HeaderBytes + 1;
        switch (type)
        {
            case RelayPacketType.ClientData:
            case RelayPacketType.ServerClientData:
            case RelayPacketType.ClientHeartbeat:
            case RelayPacketType.ServerClientHeartbeat:
                if (packet.Length < offset + TokenBytes)
                {
                    return false;
                }
                parsed = new RelayPacket(
                    type,
                    packet.Slice(offset, TokenBytes).ToArray(),
                    Array.Empty<byte>(),
                    0,
                    packet[(offset + TokenBytes)..].ToArray());
                return true;

            case RelayPacketType.HostRegister:
            case RelayPacketType.HostHeartbeat:
                if (packet.Length < offset + TokenBytes + HostTokenBytes)
                {
                    return false;
                }
                parsed = new RelayPacket(
                    type,
                    Array.Empty<byte>(),
                    packet.Slice(offset, TokenBytes).ToArray(),
                    0,
                    packet.Slice(offset + TokenBytes, HostTokenBytes).ToArray());
                return true;

            case RelayPacketType.HostData:
            case RelayPacketType.ServerHostData:
                if (packet.Length < offset + 4)
                {
                    return false;
                }
                parsed = new RelayPacket(
                    type,
                    Array.Empty<byte>(),
                    Array.Empty<byte>(),
                    BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(offset, 4)),
                    packet[(offset + 4)..].ToArray());
                return true;

            case RelayPacketType.ServerHostClientAlive:
                if (packet.Length < offset + 4)
                {
                    return false;
                }
                parsed = new RelayPacket(
                    type,
                    Array.Empty<byte>(),
                    Array.Empty<byte>(),
                    BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(offset, 4)),
                    Array.Empty<byte>());
                return true;

            case RelayPacketType.ClientProbe:
            case RelayPacketType.ServerProbe:
            case RelayPacketType.ReliableHop:
            case RelayPacketType.TransportSwitch:
                parsed = new RelayPacket(
                    type,
                    Array.Empty<byte>(),
                    Array.Empty<byte>(),
                    0,
                    packet[offset..].ToArray());
                return true;

            case RelayPacketType.GameFrame:
                if (!GameFrameWire.TryDecode(packet, out GameFrame frame))
                {
                    return false;
                }

                parsed = new RelayPacket(
                    type,
                    frame.SessionToken,
                    Array.Empty<byte>(),
                    (uint)frame.FromPeerId,
                    packet.ToArray());
                return true;

            case RelayPacketType.ControlRequest:
            case RelayPacketType.ControlResponse:
            case RelayPacketType.ControlEvent:
                if (packet.Length < offset + 4)
                {
                    return false;
                }
                parsed = new RelayPacket(
                    type,
                    Array.Empty<byte>(),
                    Array.Empty<byte>(),
                    BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(offset, 4)),
                    packet[(offset + 4)..].ToArray());
                return true;

            default:
                return false;
        }
    }

    private static byte[] BuildTokenPacket(
        RelayPacketType type,
        byte[] token,
        ReadOnlySpan<byte> payload)
    {
        if (token.Length != TokenBytes ||
            HeaderBytes + 1 + TokenBytes + payload.Length > MaxDatagramBytes)
        {
            throw new ArgumentException("Invalid relay packet size or token.");
        }

        byte[] packet = new byte[HeaderBytes + 1 + TokenBytes + payload.Length];
        Magic.CopyTo(packet, 0);
        packet[HeaderBytes] = (byte)type;
        token.CopyTo(packet, HeaderBytes + 1);
        payload.CopyTo(packet.AsSpan(HeaderBytes + 1 + TokenBytes));
        return packet;
    }

    private static byte[] BuildControlPacket(
        RelayPacketType type,
        uint requestId,
        string json)
    {
        byte[] payload = Encoding.UTF8.GetBytes(json);
        if (HeaderBytes + 1 + 4 + payload.Length > MaxDatagramBytes)
        {
            throw new ArgumentException("Relay control message is too large.");
        }

        byte[] packet = new byte[HeaderBytes + 1 + 4 + payload.Length];
        Magic.CopyTo(packet, 0);
        packet[HeaderBytes] = (byte)type;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(HeaderBytes + 1, 4), requestId);
        payload.CopyTo(packet, HeaderBytes + 5);
        return packet;
    }
}

