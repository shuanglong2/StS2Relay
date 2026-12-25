using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace StS2Relay.Gateway;

internal static class Program
{
    private static readonly ConsoleCtrlDelegate ConsoleHandler = OnConsoleCtrl;
    private static CancellationTokenSource? _lifetime;
    private static GatewayServer? _server;

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.Title = ReadConsoleTitle("杀戮尖塔 2 联机弱网网关");

        GatewayOptions options;
        try
        {
            options = GatewayOptions.Parse(args);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            PrintUsage();
            return 1;
        }

        ImpairmentEngine engine = new(options.Settings);
        using CancellationTokenSource cancellation = new();
        _lifetime = cancellation;
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            RequestStop();
        };
        AttachConsoleCloseHandler();

        await using GatewayServer server = new(options, engine);
        _server = server;
        Task runTask = server.RunAsync(cancellation.Token);

        Console.WriteLine($"弱网网关已启动: {options.ListenAddress}:{options.ListenPort} -> {options.UpstreamHost}:{options.UpstreamPort}");
        Console.WriteLine("客机请把中继地址改成网关监听端口. 主机仍直连真实服务端.");
        Console.WriteLine($"当前规则: {engine.Snapshot()}");
        PrintHelp();

        int exitCode = 0;
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                Console.Write("> ");
                string? line = await ReadLineAsync(cancellation.Token).ConfigureAwait(false);
                if (line == null)
                {
                    break;
                }

                if (!HandleCommand(line, engine, server, cancellation))
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            cancellation.Cancel();
            try
            {
                await runTask.ConfigureAwait(false);
            }
            catch (SocketException error)
            {
                Console.Error.WriteLine($"网关监听失败: {error.Message}");
                exitCode = 1;
            }
        }

        Console.WriteLine("网关已停止.");
        _server = null;
        _lifetime = null;
        return exitCode;
    }

    private static void AttachConsoleCloseHandler()
    {
        if (OperatingSystem.IsWindows())
        {
            SetConsoleCtrlHandler(ConsoleHandler, true);
        }
    }

    private static bool OnConsoleCtrl(int ctrlType)
    {
        if (ctrlType is not (0 or 1 or 2 or 5 or 6))
        {
            return false;
        }

        RequestStop();
        if (ctrlType is 2 or 5 or 6)
        {
            Thread.Sleep(800);
            Environment.Exit(0);
        }

        return true;
    }

    private static void RequestStop()
    {
        try
        {
            _lifetime?.Cancel();
        }
        catch
        {
        }

        _server?.RequestStop();
    }

    private delegate bool ConsoleCtrlDelegate(int ctrlType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleCtrlHandler(ConsoleCtrlDelegate handler, bool add);

    private static bool HandleCommand(
        string line,
        ImpairmentEngine engine,
        GatewayServer server,
        CancellationTokenSource cancellation)
    {
        string[] parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return true;
        }

        string command = parts[0].ToLowerInvariant();
        switch (command)
        {
            case "help":
            case "?":
                PrintHelp();
                return true;
            case "status":
                Console.WriteLine($"{engine.Snapshot()} tcp={server.TcpSessionCount} udp={server.UdpSessionCount}");
                return true;
            case "loss":
                return SetInt(parts, value => engine.Apply(settings => settings.LossPercent = value), engine);
            case "delay":
                return SetInt(parts, value => engine.Apply(settings => settings.DelayMilliseconds = value), engine);
            case "jitter":
                return SetInt(parts, value => engine.Apply(settings => settings.JitterMilliseconds = value), engine);
            case "rate":
                return SetInt(parts, value => engine.Apply(settings => settings.RateKilobytesPerSecond = value), engine);
            case "reorder":
                return SetInt(parts, value => engine.Apply(settings => settings.ReorderPercent = value), engine);
            case "cut":
                _ = server.DropAllAsync();
                Console.WriteLine($"已瞬断当前连接, 允许立即重连. {engine.Snapshot()}");
                return true;
            case "down":
            case "disconnect":
                engine.Apply(settings => settings.Disconnected = true);
                _ = server.DropAllAsync();
                Console.WriteLine($"已断线. {engine.Snapshot()}");
                return true;
            case "up":
            case "reconnect":
                engine.Apply(settings => settings.Disconnected = false);
                Console.WriteLine($"已恢复通路. {engine.Snapshot()}");
                return true;
            case "reset":
                engine.Apply(settings =>
                {
                    settings.LossPercent = 0;
                    settings.DelayMilliseconds = 0;
                    settings.JitterMilliseconds = 0;
                    settings.RateKilobytesPerSecond = 0;
                    settings.ReorderPercent = 0;
                    settings.Disconnected = false;
                });
                Console.WriteLine($"已恢复直通. {engine.Snapshot()}");
                return true;
            case "quit":
            case "exit":
                cancellation.Cancel();
                return false;
            default:
                Console.WriteLine("未知命令. 输入 help 查看可用命令.");
                return true;
        }
    }

    private static bool SetInt(string[] parts, Action<int> setter, ImpairmentEngine engine)
    {
        if (parts.Length < 2 ||
            !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
        {
            Console.WriteLine($"用法: {parts[0]} <数字>");
            return true;
        }

        setter(value);
        Console.WriteLine(engine.Snapshot().ToString());
        return true;
    }

    private static async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        Task<string?> read = Task.Run(Console.ReadLine, cancellationToken);
        Task cancelled = Task.Delay(Timeout.Infinite, cancellationToken);
        Task finished = await Task.WhenAny(read, cancelled).ConfigureAwait(false);
        if (finished == cancelled)
        {
            return null;
        }

        return await read.ConfigureAwait(false);
    }

    private static void PrintHelp()
    {
        Console.WriteLine("命令:");
        Console.WriteLine("  help                 显示帮助");
        Console.WriteLine("  status               查看当前规则和会话数");
        Console.WriteLine("  loss <0-100>         UDP 丢包百分比; TCP 模拟丢包重传停顿");
        Console.WriteLine("  delay <ms>           双向基础延迟");
        Console.WriteLine("  jitter <ms>          额外随机抖动");
        Console.WriteLine("  rate <KB/s>          限速, 0 表示不限速");
        Console.WriteLine("  reorder <0-100>      UDP 乱序百分比");
        Console.WriteLine("  cut                  瞬断当前连接一次, 允许立即重连");
        Console.WriteLine("  down / disconnect    立刻断开现有连接并拒绝新流量");
        Console.WriteLine("  up / reconnect       恢复通路");
        Console.WriteLine("  reset                清空全部弱网规则");
        Console.WriteLine("  quit                 退出网关");
    }

    private static void PrintUsage()
    {
        Console.WriteLine("用法: StS2Relay.Gateway [--listen 39010] [--upstream 127.0.0.1:39000] [--loss 0] [--delay 0] [--jitter 0] [--rate 0] [--reorder 0]");
    }

    private static string ReadConsoleTitle(string fallback)
    {
        string? title = Environment.GetEnvironmentVariable("STS2RELAY_CONSOLE_TITLE");
        return string.IsNullOrWhiteSpace(title) ? fallback : title.Trim();
    }
}
