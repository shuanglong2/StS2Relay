using StS2Relay.Common;

namespace StS2Relay.Server;

internal static class MulticastRouter
{
    public static IEnumerable<PeerSession> ResolveTargets(Room room, GameFrame frame)
    {
        if (frame.ToPeerId == GameFrame.BroadcastPeerId)
        {
            if (frame.FromPeerId != room.HostNetId)
            {
                yield return room.Host;
                yield break;
            }

            foreach (PeerSession client in room.Clients.Values)
            {
                yield return client;
            }

            yield break;
        }

        if (frame.ToPeerId == room.HostNetId || frame.ToPeerId == GameFrame.HostPeerId)
        {
            yield return room.Host;
            yield break;
        }

        if (room.Clients.TryGetValue(frame.ToPeerId, out PeerSession? target))
        {
            yield return target;
        }
    }
}
