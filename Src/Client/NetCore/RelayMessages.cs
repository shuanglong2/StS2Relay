using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

namespace StS2Relay.Client;

internal struct ZRelayHealSnapshotMessage : INetMessage, IPacketSerializable
{
    public uint ChecksumId;
    public NetFullCombatState Snapshot;

    public bool ShouldBroadcast => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Info;
    public bool ShouldBuffer => true;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteUInt(ChecksumId);
        writer.Write(Snapshot);
    }

    public void Deserialize(PacketReader reader)
    {
        ChecksumId = reader.ReadUInt();
        Snapshot = reader.Read<NetFullCombatState>();
    }
}

internal struct ZRelayHealAckMessage : INetMessage, IPacketSerializable
{
    public uint ChecksumId;
    public bool Success;

    public bool ShouldBroadcast => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Info;
    public bool ShouldBuffer => true;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteUInt(ChecksumId);
        writer.WriteBool(Success);
    }

    public void Deserialize(PacketReader reader)
    {
        ChecksumId = reader.ReadUInt();
        Success = reader.ReadBool();
    }
}

internal struct ZRelayReplayRequestMessage : INetMessage, IPacketSerializable
{
    public bool ShouldBroadcast => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Info;
    public bool ShouldBuffer => true;

    public void Serialize(PacketWriter writer)
    {
    }

    public void Deserialize(PacketReader reader)
    {
    }
}

internal struct ZRelayReplayChunkMessage : INetMessage, IPacketSerializable
{
    public int Index;
    public int Total;
    public byte[] Bytes = Array.Empty<byte>();

    public bool ShouldBroadcast => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Info;
    public bool ShouldBuffer => true;

    public ZRelayReplayChunkMessage()
    {
    }

    public void Serialize(PacketWriter writer)
    {
        writer.WriteInt(Index);
        writer.WriteInt(Total);
        writer.WriteInt(Bytes.Length);
        writer.WriteBytes(Bytes, Bytes.Length);
    }

    public void Deserialize(PacketReader reader)
    {
        Index = reader.ReadInt();
        Total = reader.ReadInt();
        int length = reader.ReadInt();
        Bytes = new byte[Math.Max(0, length)];
        if (length > 0)
        {
            reader.ReadBytes(Bytes, length);
        }
    }
}

internal struct ZRelayChoiceRequestMessage : INetMessage, IPacketSerializable
{
    public ulong PlayerId;
    public uint ChoiceId;

    public bool ShouldBroadcast => false;
    public NetTransferMode Mode => NetTransferMode.Unreliable;
    public LogLevel LogLevel => LogLevel.VeryDebug;
    public bool ShouldBuffer => false;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteULong(PlayerId);
        writer.WriteUInt(ChoiceId);
    }

    public void Deserialize(PacketReader reader)
    {
        PlayerId = reader.ReadULong();
        ChoiceId = reader.ReadUInt();
    }
}

internal struct ZRelayChoiceReplyMessage : INetMessage, IPacketSerializable
{
    public ulong PlayerId;
    public uint ChoiceId;
    public NetPlayerChoiceResult Result;

    public bool ShouldBroadcast => false;
    public NetTransferMode Mode => NetTransferMode.Unreliable;
    public LogLevel LogLevel => LogLevel.VeryDebug;
    public bool ShouldBuffer => false;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteULong(PlayerId);
        writer.WriteUInt(ChoiceId);
        writer.Write(Result);
    }

    public void Deserialize(PacketReader reader)
    {
        PlayerId = reader.ReadULong();
        ChoiceId = reader.ReadUInt();
        Result = reader.Read<NetPlayerChoiceResult>();
    }
}

internal struct ZRelaySeatMessage : INetMessage, IPacketSerializable
{
    public ulong PlayerId;
    public bool Retain;
    public string Name = string.Empty;

    public bool ShouldBroadcast => true;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Info;
    public bool ShouldBuffer => true;

    public ZRelaySeatMessage()
    {
    }

    public void Serialize(PacketWriter writer)
    {
        writer.WriteULong(PlayerId);
        writer.WriteBool(Retain);
        writer.WriteString(Name ?? string.Empty);
    }

    public void Deserialize(PacketReader reader)
    {
        PlayerId = reader.ReadULong();
        Retain = reader.ReadBool();
        Name = reader.ReadString();
    }
}
