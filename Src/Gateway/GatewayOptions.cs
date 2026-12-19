using System.Globalization;
using System.Net;

namespace StS2Relay.Gateway;

internal sealed class GatewayOptions
{
    public const int DefaultListenPort = 39010;
    public const int DefaultUpstreamPort = 39000;

    public IPAddress ListenAddress { get; init; } = IPAddress.Any;
    public int ListenPort { get; init; } = DefaultListenPort;
    public string UpstreamHost { get; init; } = "127.0.0.1";
    public int UpstreamPort { get; init; } = DefaultUpstreamPort;
    public ImpairmentSettings Settings { get; init; } = new();

    public static GatewayOptions Parse(string[] args)
    {
        IPAddress listenAddress = IPAddress.Any;
        int listenPort = DefaultListenPort;
        string upstreamHost = "127.0.0.1";
        int upstreamPort = DefaultUpstreamPort;
        ImpairmentSettings settings = new();

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            string? next = i + 1 < args.Length ? args[i + 1] : null;
            switch (arg)
            {
                case "--listen" when next != null:
                    ParseEndpoint(next, ref listenAddress, ref listenPort, allowHost: true);
                    i++;
                    break;
                case "--upstream" when next != null:
                    ParseUpstream(next, ref upstreamHost, ref upstreamPort);
                    i++;
                    break;
                case "--loss" when next != null && TryInt(next, out int loss):
                    settings.LossPercent = loss;
                    i++;
                    break;
                case "--delay" when next != null && TryInt(next, out int delay):
                    settings.DelayMilliseconds = delay;
                    i++;
                    break;
                case "--jitter" when next != null && TryInt(next, out int jitter):
                    settings.JitterMilliseconds = jitter;
                    i++;
                    break;
                case "--rate" when next != null && TryInt(next, out int rate):
                    settings.RateKilobytesPerSecond = rate;
                    i++;
                    break;
                case "--reorder" when next != null && TryInt(next, out int reorder):
                    settings.ReorderPercent = reorder;
                    i++;
                    break;
            }
        }

        settings.Clamp();
        return new GatewayOptions
        {
            ListenAddress = listenAddress,
            ListenPort = listenPort,
            UpstreamHost = upstreamHost,
            UpstreamPort = upstreamPort,
            Settings = settings
        };
    }

    private static void ParseEndpoint(string text, ref IPAddress address, ref int port, bool allowHost)
    {
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int onlyPort) &&
            onlyPort is >= 1 and <= 65535)
        {
            port = onlyPort;
            return;
        }

        int split = text.LastIndexOf(':');
        if (split <= 0 || split == text.Length - 1)
        {
            throw new ArgumentException($"无法解析监听地址: {text}");
        }

        string host = text[..split];
        if (!int.TryParse(text[(split + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out port) ||
            port is < 1 or > 65535)
        {
            throw new ArgumentException($"无法解析监听端口: {text}");
        }

        if (allowHost &&
            !string.Equals(host, "0.0.0.0", StringComparison.Ordinal) &&
            IPAddress.TryParse(host, out IPAddress? parsed))
        {
            address = parsed;
        }
    }

    private static void ParseUpstream(string text, ref string host, ref int port)
    {
        int split = text.LastIndexOf(':');
        if (split <= 0 || split == text.Length - 1)
        {
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int onlyPort) &&
                onlyPort is >= 1 and <= 65535)
            {
                port = onlyPort;
                return;
            }

            throw new ArgumentException($"无法解析上游地址: {text}");
        }

        host = text[..split];
        if (!int.TryParse(text[(split + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out port) ||
            port is < 1 or > 65535)
        {
            throw new ArgumentException($"无法解析上游端口: {text}");
        }
    }

    private static bool TryInt(string text, out int value) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
}
