using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace StS2Relay.Client;

internal sealed record LanRoom(string Name, string Host, int Port, int Players, int MaxPlayers);

internal static class LanBeacon
{
    public const int BeaconPort = 39001;
    private const string Magic = "STS2R1";

    private static readonly object Sync = new();
    private static CancellationTokenSource? _broadcast;

    public static void StartHost(int gamePort)
    {
        Stop();
        CancellationTokenSource cts = new();
        lock (Sync)
        {
            _broadcast = cts;
        }

        _ = Task.Run(() => BroadcastLoopAsync(gamePort, cts.Token));
    }

    public static void Stop()
    {
        CancellationTokenSource? cts;
        lock (Sync)
        {
            cts = _broadcast;
            _broadcast = null;
        }

        if (cts == null)
        {
            return;
        }

        cts.Cancel();
        cts.Dispose();
    }

    public static async Task<IReadOnlyList<LanRoom>> DiscoverAsync(CancellationToken cancellationToken)
    {
        Dictionary<string, LanRoom> rooms = new(StringComparer.OrdinalIgnoreCase);
        using UdpClient udp = new(AddressFamily.InterNetwork);
        udp.EnableBroadcast = true;
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, BeaconPort));
        using CancellationTokenSource window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        window.CancelAfter(TimeSpan.FromMilliseconds(1600));
        while (!window.IsCancellationRequested)
        {
            try
            {
                UdpReceiveResult result = await udp.ReceiveAsync(window.Token);
                if (TryRead(result.Buffer, result.RemoteEndPoint, out LanRoom? room) && room != null)
                {
                    rooms[room.Host + ":" + room.Port.ToString()] = room;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException error) when (error.SocketErrorCode == SocketError.ConnectionReset)
            {
            }
            catch (SocketException)
            {
                break;
            }
        }

        return rooms.Values.ToList();
    }

    private static async Task BroadcastLoopAsync(int gamePort, CancellationToken cancellationToken)
    {
        using UdpClient udp = new(AddressFamily.InterNetwork);
        udp.EnableBroadcast = true;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                byte[] packet = Encode(new LanRoom(
                    RelayConfig.EffectiveNickname + "的房间",
                    "0.0.0.0",
                    gamePort,
                    1,
                    4));
                foreach (IPEndPoint target in BroadcastTargets().Distinct())
                {
                    try
                    {
                        await udp.SendAsync(packet, target, cancellationToken);
                    }
                    catch (SocketException)
                    {
                    }
                }

                await Task.Delay(TimeSpan.FromMilliseconds(1500), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception error)
            {
                RelayLog.Warn($"局域网广播失败: {error.Message}");
                break;
            }
        }
    }

    private static IEnumerable<IPEndPoint> BroadcastTargets()
    {
        yield return new IPEndPoint(IPAddress.Broadcast, BeaconPort);
        foreach (System.Net.NetworkInformation.NetworkInterface nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up)
            {
                continue;
            }

            foreach (System.Net.NetworkInformation.UnicastIPAddressInformation address in nic.GetIPProperties().UnicastAddresses)
            {
                if (address.Address.AddressFamily != AddressFamily.InterNetwork || address.IPv4Mask == null)
                {
                    continue;
                }

                byte[] ip = address.Address.GetAddressBytes();
                byte[] mask = address.IPv4Mask.GetAddressBytes();
                byte[] broadcast = new byte[4];
                for (int i = 0; i < 4; i++)
                {
                    broadcast[i] = (byte)(ip[i] | ~mask[i]);
                }

                yield return new IPEndPoint(new IPAddress(broadcast), BeaconPort);
            }
        }
    }

    private static byte[] Encode(LanRoom room)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(room);
        byte[] magic = Encoding.ASCII.GetBytes(Magic);
        byte[] packet = new byte[magic.Length + body.Length];
        magic.CopyTo(packet, 0);
        body.CopyTo(packet, magic.Length);
        return packet;
    }

    private static bool TryRead(byte[] packet, IPEndPoint remote, out LanRoom? room)
    {
        room = null;
        byte[] magic = Encoding.ASCII.GetBytes(Magic);
        if (packet.Length <= magic.Length || !packet.AsSpan(0, magic.Length).SequenceEqual(magic))
        {
            return false;
        }

        try
        {
            LanRoom? parsed = JsonSerializer.Deserialize<LanRoom>(packet.AsSpan(magic.Length));
            if (parsed == null || parsed.Port is < 1 or > 65535)
            {
                return false;
            }

            room = parsed with { Host = remote.Address.ToString() };
            return true;
        }
        catch
        {
            return false;
        }
    }
}
