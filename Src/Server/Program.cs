using System.Runtime.InteropServices;
using System.Text;
using System.Net.Sockets;

namespace StS2Relay.Server;

internal static class Program
{
    private static readonly ConsoleCtrlDelegate ConsoleHandler = OnConsoleCtrl;
    private static CancellationTokenSource? _lifetime;
    private static RelayServer? _server;

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.Title = ReadConsoleTitle("杀戮尖塔 2 联机优化服务器");

        string configPath = ServerConfig.DefaultPath;
        int? requestedPort = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--config" when i + 1 < args.Length:
                    configPath = args[++i];
                    break;
                case "--port" when i + 1 < args.Length &&
                    int.TryParse(args[++i], out int parsed) &&
                    parsed is >= 1 and <= 65535:
                    requestedPort = parsed;
                    break;
            }
        }

        ServerConfigData config = ServerConfig.LoadOrCreate(configPath, requestedPort);
        Console.WriteLine($"配置文件：{Path.GetFullPath(configPath)}");

        using CancellationTokenSource cancellation = new();
        _lifetime = cancellation;
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            RequestStop();
        };
        AttachConsoleCloseHandler();

        try
        {
            RelayServer server = new(config);
            _server = server;
            await server.RunAsync(cancellation.Token);
            return 0;
        }
        catch (SocketException error)
        {
            Console.Error.WriteLine($"无法监听 TCP/UDP {config.ListenPort}：{error.Message}");
            Console.Error.WriteLine("请确认端口未被占用，且 TCP 与 UDP 均已放行。");
            return 1;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally
        {
            _server = null;
            _lifetime = null;
        }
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

    private static string ReadConsoleTitle(string fallback)
    {
        string? title = Environment.GetEnvironmentVariable("STS2RELAY_CONSOLE_TITLE");
        return string.IsNullOrWhiteSpace(title) ? fallback : title.Trim();
    }

    private delegate bool ConsoleCtrlDelegate(int ctrlType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleCtrlHandler(ConsoleCtrlDelegate handler, bool add);
}

