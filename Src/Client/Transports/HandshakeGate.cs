using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

namespace StS2Relay.Client;

internal static class HandshakeGate
{
    private static readonly byte[] Magic = HandshakeManager.magicBytes;

    public static bool IsHandshakePacket(byte[] payload) =>
        payload.Length >= Magic.Length &&
        payload.AsSpan(0, Magic.Length).SequenceEqual(Magic);

    public static bool IsHandshaking(INetHandler handler, ulong peerId)
    {
        HandshakeManager? manager = handler switch
        {
            NetHostGameService host => host._handshakeManager,
            NetClientGameService client => client._handshakeManager,
            _ => null
        };
        return manager?.IsHandshaking(peerId) ?? false;
    }
}
