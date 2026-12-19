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
    public uint RequestId;

    public bool ShouldBroadcast => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Info;
    public bool ShouldBuffer => false;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteUInt(RequestId);
    }

    public void Deserialize(PacketReader reader)
    {
        RequestId = reader.ReadUInt();
    }
}

internal struct ZRelayReplayChunkMessage : INetMessage, IPacketSerializable
{
    public uint RequestId;
    public int Index;
    public int Total;
    public byte[] Bytes = Array.Empty<byte>();

    public bool ShouldBroadcast => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Info;
    public bool ShouldBuffer => false;

    public ZRelayReplayChunkMessage()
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
    public NetTransferMode Mode => NetTransferMode.Reliable;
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
    public NetTransferMode Mode => NetTransferMode.Reliable;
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

internal struct ZRelayCursorSyncMessage : INetMessage, IPacketSerializable
{
    public uint NextActionId;
    public uint NextHookId;
    public uint NextChecksumId;
    public List<uint> ChoiceIds = new();
    public List<int> NextRewardIds = new();

    public bool ShouldBroadcast => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Info;
    public bool ShouldBuffer => false;

    public ZRelayCursorSyncMessage()
    {
    }

    public void Serialize(PacketWriter writer)
    {
        writer.WriteUInt(NextActionId);
        writer.WriteUInt(NextHookId);
        writer.WriteUInt(NextChecksumId);
        writer.WriteInt(ChoiceIds.Count);
        foreach (uint choiceId in ChoiceIds)
        {
            writer.WriteUInt(choiceId);
        }

        writer.WriteInt(NextRewardIds.Count);
        foreach (int rewardId in NextRewardIds)
        {
            writer.WriteInt(rewardId);
        }
    }

    public void Deserialize(PacketReader reader)
    {
        NextActionId = reader.ReadUInt();
        NextHookId = reader.ReadUInt();
        NextChecksumId = reader.ReadUInt();
        int choiceCount = Math.Max(0, reader.ReadInt());
        ChoiceIds = new List<uint>(choiceCount);
        for (int i = 0; i < choiceCount; i++)
        {
            ChoiceIds.Add(reader.ReadUInt());
        }

        int rewardCount = Math.Max(0, reader.ReadInt());
        NextRewardIds = new List<int>(rewardCount);
        for (int i = 0; i < rewardCount; i++)
        {
            NextRewardIds.Add(reader.ReadInt());
        }
    }
}

internal struct ZRelayRejoinReadyMessage : INetMessage, IPacketSerializable
{
    public bool ShouldBroadcast => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Info;
    public bool ShouldBuffer => false;

    public void Serialize(PacketWriter writer)
    {
    }

    public void Deserialize(PacketReader reader)
    {
    }
}
