namespace StS2Relay.Common;

public static class RelayConstants
{
    public const int ProtocolVersion = 3;
    public const int DefaultPort = 39000;
    public const int LanBeaconPort = 39001;
    public const int DefaultDirectPort = 39002;
    public const int TokenBytes = 16;
    public const int HostTokenBytes = 32;
    public const int RoomCodeLength = 6;
    public const int FreezeWaitSeconds = 300;
    public const int ReliableWindow = 128;
    public const int ReliableRetryMilliseconds = 80;
    public const int UdpProbeAttempts = 3;
    public const int UdpProbeTimeoutMilliseconds = 1500;
    public const int UdpFallbackSilenceMilliseconds = 1500;
    public const int MaxUdpFrameBytes = 14000;
    public const int MaxFramePayloadBytes = 4 * 1024 * 1024;
    public const int MaxTcpBinaryBytes = MaxFramePayloadBytes + 1024;
    public const int MaxControlJsonBytes = 65536;
    public const int SnapshotChunkBytes = 12000;
}
