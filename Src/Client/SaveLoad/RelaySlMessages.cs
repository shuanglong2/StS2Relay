using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

namespace StS2Relay.Client;

internal enum RelaySlCancelReason : byte
{
    Rejected = 0,
    Timeout = 1,
    InvalidState = 2
}

internal struct ZRelaySlInitiateMessage : INetMessage, IPacketSerializable
{
    public uint ClientRequestId;

    public bool ShouldBroadcast => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Info;
    public bool ShouldBuffer => false;

    public void Serialize(PacketWriter writer) => writer.WriteUInt(ClientRequestId);

    public void Deserialize(PacketReader reader) => ClientRequestId = reader.ReadUInt();
}

internal struct ZRelaySlInitiateResponseMessage : INetMessage, IPacketSerializable
{
    public uint ClientRequestId;
    public uint HostRequestId;
    public bool Approved;
    public RelaySlCancelReason Reason;
    public bool WaitingForOtherPlayers;

    public bool ShouldBroadcast => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Info;
    public bool ShouldBuffer => false;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteUInt(ClientRequestId);
        writer.WriteUInt(HostRequestId);
        writer.WriteBool(Approved);
        writer.WriteByte((byte)Reason);
        writer.WriteBool(WaitingForOtherPlayers);
    }

    public void Deserialize(PacketReader reader)
    {
        ClientRequestId = reader.ReadUInt();
        HostRequestId = reader.ReadUInt();
        Approved = reader.ReadBool();
        Reason = (RelaySlCancelReason)reader.ReadByte();
        WaitingForOtherPlayers = reader.ReadBool();
    }
}

internal struct ZRelaySlRequestMessage : INetMessage, IPacketSerializable
{
    public uint RequestId;
    public bool RequiresConfirmation;
    public ulong InitiatorPlayerId;
    public bool Automatic;

    public bool ShouldBroadcast => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Info;
    public bool ShouldBuffer => false;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteUInt(RequestId);
        writer.WriteBool(RequiresConfirmation);
        writer.WriteULong(InitiatorPlayerId);
        writer.WriteBool(Automatic);
    }

    public void Deserialize(PacketReader reader)
    {
        RequestId = reader.ReadUInt();
        RequiresConfirmation = reader.ReadBool();
        InitiatorPlayerId = reader.ReadULong();
        Automatic = reader.ReadBool();
    }
}

internal struct ZRelaySlVoteMessage : INetMessage, IPacketSerializable
{
    public uint RequestId;
    public bool Approved;

    public bool ShouldBroadcast => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Info;
    public bool ShouldBuffer => false;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteUInt(RequestId);
        writer.WriteBool(Approved);
    }

    public void Deserialize(PacketReader reader)
    {
        RequestId = reader.ReadUInt();
        Approved = reader.ReadBool();
    }
}

internal struct ZRelaySlSaveChunkMessage : INetMessage, IPacketSerializable
{
    public uint RequestId;
    public int Index;
    public int Total;
    public byte[] Bytes = Array.Empty<byte>();

    public bool ShouldBroadcast => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Info;
    public bool ShouldBuffer => false;

    public ZRelaySlSaveChunkMessage()
    {
    }

    public void Serialize(PacketWriter writer)
    {
        writer.WriteUInt(RequestId);
        writer.WriteInt(Index);
        writer.WriteInt(Total);
        writer.WriteInt(Bytes.Length);
        writer.WriteBytes(Bytes, Bytes.Length);
    }

    public void Deserialize(PacketReader reader)
    {
        RequestId = reader.ReadUInt();
        Index = reader.ReadInt();
        Total = reader.ReadInt();
        int length = Math.Clamp(reader.ReadInt(), 0, StS2Relay.Common.RelayConstants.MaxFramePayloadBytes);
        Bytes = new byte[length];
        if (length > 0)
        {
            reader.ReadBytes(Bytes, length);
        }
    }
}

internal struct ZRelaySlSaveReceivedMessage : INetMessage, IPacketSerializable
{
    public uint RequestId;
    public bool Accepted;

    public bool ShouldBroadcast => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Info;
    public bool ShouldBuffer => false;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteUInt(RequestId);
        writer.WriteBool(Accepted);
    }

    public void Deserialize(PacketReader reader)
    {
        RequestId = reader.ReadUInt();
        Accepted = reader.ReadBool();
    }
}

internal struct ZRelaySlExecuteMessage : INetMessage, IPacketSerializable
{
    public uint RequestId;
    public int RoomIndex;
    public int NextRoomId;

    public bool ShouldBroadcast => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Info;
    public bool ShouldBuffer => false;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteUInt(RequestId);
        writer.WriteInt(RoomIndex);
        writer.WriteInt(NextRoomId);
    }

    public void Deserialize(PacketReader reader)
    {
        RequestId = reader.ReadUInt();
        RoomIndex = reader.ReadInt();
        NextRoomId = reader.ReadInt();
    }
}

internal struct ZRelaySlBarrierReadyMessage : INetMessage, IPacketSerializable
{
    public uint RequestId;
    public byte Stage;

    public bool ShouldBroadcast => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Info;
    public bool ShouldBuffer => false;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteUInt(RequestId);
        writer.WriteByte(Stage);
    }

    public void Deserialize(PacketReader reader)
    {
        RequestId = reader.ReadUInt();
        Stage = reader.ReadByte();
    }
}

internal struct ZRelaySlBarrierGoMessage : INetMessage, IPacketSerializable
{
    public uint RequestId;
    public byte Stage;

    public bool ShouldBroadcast => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Info;
    public bool ShouldBuffer => false;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteUInt(RequestId);
        writer.WriteByte(Stage);
    }

    public void Deserialize(PacketReader reader)
    {
        RequestId = reader.ReadUInt();
        Stage = reader.ReadByte();
    }
}

internal struct ZRelaySlCancelMessage : INetMessage, IPacketSerializable
{
    public uint RequestId;
    public RelaySlCancelReason Reason;
    public ulong RelatedPlayerId;

    public bool ShouldBroadcast => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Info;
    public bool ShouldBuffer => false;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteUInt(RequestId);
        writer.WriteByte((byte)Reason);
        writer.WriteULong(RelatedPlayerId);
    }

    public void Deserialize(PacketReader reader)
    {
        RequestId = reader.ReadUInt();
        Reason = (RelaySlCancelReason)reader.ReadByte();
        RelatedPlayerId = reader.ReadULong();
    }
}
