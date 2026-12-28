using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace StS2Relay.LiveTests;

internal sealed class LiveEnvironment : IDisposable
{
    public const int ServerPort = 39000;
    public const int GatewayPort = 39010;

    private readonly List<Process> _owned = [];
    private StreamWriter? _gatewayIn;
    private StreamWriter? _gatewayLog;
    private StreamWriter? _serverLog;

    public string RepoRoot { get; }
    public string LiveRoot { get; }
    public string OriginDir { get; }
    public string GodotDir { get; }
    public string LogsDir { get; }
    public Process? Server { get; private set; }
    public Process? Gateway { get; private set; }
    public Process? Host { get; private set; }
    public Process? Client { get; private set; }

    public LiveEnvironment()
    {
        RepoRoot = FindRepoRoot();
        string sts2Root = Directory.GetParent(Directory.GetParent(RepoRoot)!.FullName)!.FullName;
        LiveRoot = Path.Combine(RepoRoot, "Build", "origin-live");
        OriginDir = Path.Combine(sts2Root, "Origin");
        GodotDir = Path.Combine(sts2Root, "Tools", "GoDot");
        LogsDir = Path.Combine(LiveRoot, "logs");
    }

    public string HostStatusPath => Path.Combine(LogsDir, "host-status.json");
    public string ClientStatusPath => Path.Combine(LogsDir, "client-status.json");
    public string HostCmdPath => Path.Combine(LogsDir, "host-cmd.txt");
    public string ClientCmdPath => Path.Combine(LogsDir, "client-cmd.txt");
    public string ReportPath => Path.Combine(LogsDir, "live-test-report.json");

    public void Prepare()
    {
        if (!File.Exists(Path.Combine(OriginDir, "project.godot")))
        {
            throw new InvalidOperationException("找不到 Origin 工程: " + OriginDir);
        }

        string originDll = Path.Combine(OriginDir, ".godot", "mono", "temp", "bin", "Debug", "sts2.dll");
        if (!File.Exists(originDll))
        {
            throw new InvalidOperationException("找不到 Origin Debug 的 sts2.dll: " + originDll);
        }

        Directory.CreateDirectory(LiveRoot);
        Directory.CreateDirectory(LogsDir);
        Directory.CreateDirectory(RoleDataDir("host"));
        Directory.CreateDirectory(RoleDataDir("client"));
        EnsurePrivateDotnet();
        EnsureGodotRole("host");
        EnsureGodotRole("client");
        EnsureServerFiles();
        EnsureGatewayFiles();
        EnsureClientMod("host");
        EnsureClientMod("client");
        WriteRelayConfig("host", "DebugHost", "10001", ServerPort);
        WriteRelayConfig("client", "DebugClient", "10002", GatewayPort);
        ClearTicket("host");
        ClearTicket("client");
    }

    private void ClearTicket(string role)
    {
        string path = Path.Combine(RoleDataDir(role), "SlayTheSpire2", "sts2_relay_optimizer", "reconnect-ticket.json");
        TryDelete(path);
    }

    private static void EnsureNet9(Process process, string role)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(25);
        string? core = null;
        while (DateTime.UtcNow < deadline)
        {
            process.Refresh();
            if (process.HasExited)
            {
                throw new InvalidOperationException(role + " 在加载运行时前退出.");
            }

            try
            {
                foreach (ProcessModule module in process.Modules)
                {
                    if (module.ModuleName.Equals("coreclr.dll", StringComparison.OrdinalIgnoreCase))
                    {
                        core = module.FileName;
                        break;
                    }
                }
            }
            catch
            {
            }

            if (core != null)
            {
                break;
            }

            Thread.Sleep(250);
        }

        if (core == null || !core.Contains("9.0", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(role + " 没有使用 .NET 9, 当前 " + (core ?? "未知") + ". Harmony 无法在 .NET 11 上打补丁, 客机会连不上中继.");
        }
    }

    public void StopAll()
    {
        StopRole("client");
        StopRole("host");
        StopOwned(Gateway, GatewayExe);
        StopOwned(Server, ServerExe);
        Gateway = null;
        Server = null;
        Host = null;
        Client = null;
        CloseTitledWindows();
        WaitPortFree(GatewayPort, 8);
        WaitPortFree(ServerPort, 8);
    }

    public void StartServer()
    {
        if (PortInUse(ServerPort))
        {
            throw new InvalidOperationException("端口 39000 已被占用.");
        }

        string logPath = Path.Combine(LogsDir, "server.out.log");
        _serverLog = new StreamWriter(new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        Process process = StartLogged(
            ServerExe,
            Path.GetDirectoryName(ServerExe)!,
            ["--port", ServerPort.ToString(), "--config", ServerConfigPath],
            "Server",
            _serverLog);
        Server = process;
        WaitPortListen(ServerPort, 20);
    }

    public void StartGateway()
    {
        if (PortInUse(GatewayPort))
        {
            throw new InvalidOperationException("端口 39010 已被占用.");
        }

        string logPath = Path.Combine(LogsDir, "gateway.out.log");
        _gatewayLog = new StreamWriter(new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        ProcessStartInfo start = new()
        {
            FileName = GatewayExe,
            WorkingDirectory = Path.GetDirectoryName(GatewayExe)!,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("--listen");
        start.ArgumentList.Add(GatewayPort.ToString());
        start.ArgumentList.Add("--upstream");
        start.ArgumentList.Add("127.0.0.1:" + ServerPort);
        start.Environment["STS2RELAY_CONSOLE_TITLE"] = "Gateway";
        Process process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 Gateway.");
        process.OutputDataReceived += (_, args) =>
        {
            if (args.Data != null)
            {
                _gatewayLog.WriteLine(args.Data);
            }
        };
        process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data != null)
            {
                _gatewayLog.WriteLine(args.Data);
            }
        };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _owned.Add(process);
        Gateway = process;
        _gatewayIn = process.StandardInput;
        WaitPortListen(GatewayPort, 20);
    }

    public void StartHost()
    {
        Host = StartGame("host", "40,40", "Slay the Spire 2 [Host]");
    }

    public void StartClient()
    {
        WriteRelayConfig("client", "DebugClient", "10002", GatewayPort);
        Client = StartGame("client", "1020,40", "Slay the Spire 2 [Client]");
    }

    public void RestartClient()
    {
        StopRole("client");
        WaitProcessGone(RoleExe("client"), 10);
        StartClient();
    }

    public void KillClient()
    {
        StopRole("client");
        WaitProcessGone(RoleExe("client"), 10);
        Client = null;
    }

    public async Task GatewayCommandAsync(string command)
    {
        if (_gatewayIn == null)
        {
            throw new InvalidOperationException("Gateway 标准输入不可用.");
        }

        await _gatewayIn.WriteLineAsync(command);
        await _gatewayIn.FlushAsync();
        _gatewayLog?.WriteLine("> " + command);
    }

    public bool PortInUse(int port) =>
        IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(endpoint => endpoint.Port == port);

    public string? ReadWindowTitle(Process? process)
    {
        if (process == null)
        {
            return null;
        }

        try
        {
            process.Refresh();
            if (process.HasExited || process.MainWindowHandle == IntPtr.Zero)
            {
                return null;
            }

            StringBuilder text = new(512);
            _ = GetWindowText(process.MainWindowHandle, text, text.Capacity);
            return text.ToString();
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        try
        {
            _gatewayIn?.Dispose();
        }
        catch
        {
        }

        _gatewayLog?.Dispose();
        _serverLog?.Dispose();
    }

    private Process StartGame(string role, string position, string title)
    {
        EnsureClientMod(role);
        string logFile = Path.Combine(LogsDir, role + "-godot.log");
        TryDelete(logFile);
        TryDelete(role == "host" ? HostStatusPath : ClientStatusPath);
        TryDelete(role == "host" ? HostCmdPath : ClientCmdPath);

        ProcessStartInfo start = new()
        {
            FileName = RoleExe(role),
            WorkingDirectory = RoleDir(role),
            UseShellExecute = false
        };
        start.ArgumentList.Add("--path");
        start.ArgumentList.Add(OriginDir);
        start.ArgumentList.Add("--windowed");
        start.ArgumentList.Add("--resolution");
        start.ArgumentList.Add("960x540");
        start.ArgumentList.Add("--position");
        start.ArgumentList.Add(position);
        start.ArgumentList.Add("--log-file");
        start.ArgumentList.Add(logFile);
        start.ArgumentList.Add("--relay-debug");
        start.ArgumentList.Add("--relay-role=" + role);
        start.ArgumentList.Add("--relay-drive=manual");
        start.ArgumentList.Add("--relay-status=" + (role == "host" ? HostStatusPath : ClientStatusPath));
        start.ArgumentList.Add("--relay-cmd=" + (role == "host" ? HostCmdPath : ClientCmdPath));
        string dotnetRoot = Path.Combine(LiveRoot, "dotnet9");
        List<string> inherited = start.Environment.Keys
            .Where(key =>
                key.StartsWith("DOTNET", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("COREHOST", StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (string key in inherited)
        {
            start.Environment.Remove(key);
        }

        start.Environment["APPDATA"] = RoleDataDir(role);
        start.Environment["LOCALAPPDATA"] = RoleDataDir(role);
        start.Environment["DOTNET_ROOT"] = dotnetRoot;
        start.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
        Console.WriteLine($"{role} 清掉继承运行时变量: {string.Join(", ", inherited)}");
        Console.WriteLine($"{role} DOTNET_ROOT={start.Environment["DOTNET_ROOT"]}");

        Process process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 " + role);
        _owned.Add(process);
        WaitWindow(process, 40);
        EnsureNet9(process, role);
        for (int i = 0; i < 20; i++)
        {
            SetWindowTitle(process, title);
            Thread.Sleep(250);
        }

        return process;
    }

    private Process StartLogged(string exe, string workDir, string[] args, string title, StreamWriter log)
    {
        ProcessStartInfo start = new()
        {
            FileName = exe,
            WorkingDirectory = workDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (string arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        start.Environment["STS2RELAY_CONSOLE_TITLE"] = title;
        Process process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 " + title);
        process.OutputDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data != null)
            {
                log.WriteLine(eventArgs.Data);
            }
        };
        process.ErrorDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data != null)
            {
                log.WriteLine(eventArgs.Data);
            }
        };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _owned.Add(process);
        return process;
    }

    private void EnsurePrivateDotnet()
    {
        string dotnetRoot = Path.Combine(LiveRoot, "dotnet9");
        string install = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet");
        string? fxr = HighestVersionDir(Path.Combine(install, "host", "fxr"), "9.");
        string? runtime8 = HighestVersionDir(Path.Combine(install, "shared", "Microsoft.NETCore.App"), "8.");
        string? runtime9 = HighestVersionDir(Path.Combine(install, "shared", "Microsoft.NETCore.App"), "9.");
        if (fxr == null || runtime8 == null || runtime9 == null)
        {
            throw new InvalidOperationException("需要本机已安装 .NET 8 和 .NET 9 运行时.");
        }

        CopyIfMissing(fxr, Path.Combine(dotnetRoot, "host", "fxr", Path.GetFileName(fxr)));
        CopyIfMissing(runtime8, Path.Combine(dotnetRoot, "shared", "Microsoft.NETCore.App", Path.GetFileName(runtime8)));
        CopyIfMissing(runtime9, Path.Combine(dotnetRoot, "shared", "Microsoft.NETCore.App", Path.GetFileName(runtime9)));
    }

    private void EnsureGodotRole(string role)
    {
        string roleDir = RoleDir(role);
        Directory.CreateDirectory(roleDir);
        string godotExe = Path.Combine(GodotDir, "Godot_v4.5.1-stable_mono_win64.exe");
        string godotSharp = Path.Combine(GodotDir, "GodotSharp");
        if (!File.Exists(godotExe) || !Directory.Exists(godotSharp))
        {
            throw new InvalidOperationException("找不到 Godot: " + godotExe);
        }

        string destExe = RoleExe(role);
        if (!File.Exists(destExe) || FindProcess(destExe) == null)
        {
            File.Copy(godotExe, destExe, overwrite: true);
        }

        string destSharp = Path.Combine(roleDir, "GodotSharp");
        if (!Directory.Exists(destSharp))
        {
            CopyDirectory(godotSharp, destSharp);
        }
    }

    private void EnsureServerFiles()
    {
        string publish = Path.Combine(RepoRoot, "Publish", "server", "windows-x64", "StS2Relay.Server.exe");
        if (!File.Exists(publish))
        {
            throw new InvalidOperationException("找不到服务端产物: " + publish);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(ServerExe)!);
        if (FindProcess(ServerExe) == null)
        {
            File.Copy(publish, ServerExe, overwrite: true);
        }

        if (!File.Exists(ServerConfigPath))
        {
            var config = new
            {
                ListenPort = ServerPort,
                BindAddress = "127.0.0.1",
                GraceSeconds = 300,
                DegradedAfterMilliseconds = 1500,
                MaxRooms = 16
            };
            File.WriteAllText(ServerConfigPath, JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private void EnsureGatewayFiles()
    {
        string publish = Path.Combine(RepoRoot, "Publish", "gateway", "windows-x64", "StS2Relay.Gateway.exe");
        if (!File.Exists(publish))
        {
            throw new InvalidOperationException("找不到网关产物: " + publish);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(GatewayExe)!);
        if (FindProcess(GatewayExe) == null)
        {
            File.Copy(publish, GatewayExe, overwrite: true);
        }
    }

    private void EnsureClientMod(string role)
    {
        string publish = Path.Combine(RepoRoot, "Publish", "client", "sts2relay");
        string dll = Path.Combine(publish, "sts2relay.dll");
        if (!File.Exists(dll))
        {
            throw new InvalidOperationException("找不到客户端模组产物: " + publish);
        }

        if (FindProcess(RoleExe(role)) != null)
        {
            return;
        }

        string modDir = Path.Combine(RoleDir(role), "mods", "sts2relay");
        Directory.CreateDirectory(modDir);
        foreach (string file in Directory.GetFiles(publish))
        {
            File.Copy(file, Path.Combine(modDir, Path.GetFileName(file)), overwrite: true);
        }
    }

    private void WriteRelayConfig(string role, string nickname, string netId, int port)
    {
        string dir = Path.Combine(RoleDataDir(role), "SlayTheSpire2", "sts2_relay_optimizer");
        Directory.CreateDirectory(dir);
        var data = new Dictionary<string, object?>
        {
            ["Enabled"] = true,
            ["Mode"] = 3,
            ["ServerHost"] = "127.0.0.1",
            ["ServerPort"] = port,
            ["DirectHost"] = "",
            ["DirectPort"] = 39002,
            ["Nickname"] = nickname,
            ["ClientNetId"] = netId
        };
        File.WriteAllText(Path.Combine(dir, "config.json"), JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
    }

    private void StopRole(string role) => StopOwned(role == "host" ? Host : Client, RoleExe(role));

    private void StopOwned(Process? process, string exePath)
    {
        Process? live = process is { HasExited: false } ? process : FindProcess(exePath);
        if (live == null)
        {
            return;
        }

        try
        {
            live.Kill(entireProcessTree: true);
            live.WaitForExit(5000);
        }
        catch
        {
        }
    }

    private static Process? FindProcess(string exePath)
    {
        string full = Path.GetFullPath(exePath);
        foreach (Process process in Process.GetProcesses())
        {
            try
            {
                if (!process.HasExited &&
                    !string.IsNullOrWhiteSpace(process.MainModule?.FileName) &&
                    string.Equals(Path.GetFullPath(process.MainModule.FileName), full, StringComparison.OrdinalIgnoreCase))
                {
                    return process;
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private void WaitPortListen(int port, int timeoutSeconds)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            if (PortInUse(port))
            {
                return;
            }

            Thread.Sleep(200);
        }

        throw new TimeoutException("等待端口 " + port + " 监听超时.");
    }

    private void WaitPortFree(int port, int timeoutSeconds)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            if (!PortInUse(port))
            {
                return;
            }

            Thread.Sleep(200);
        }
    }

    private static void WaitWindow(Process process, int timeoutSeconds)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            process.Refresh();
            if (process.HasExited)
            {
                throw new InvalidOperationException("游戏进程已退出, PID " + process.Id);
            }

            if (process.MainWindowHandle != IntPtr.Zero)
            {
                return;
            }

            Thread.Sleep(200);
        }

        throw new TimeoutException("等待游戏窗口超时, PID " + process.Id);
    }

    private static void WaitProcessGone(string exePath, int timeoutSeconds)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            if (FindProcess(exePath) == null)
            {
                return;
            }

            Thread.Sleep(200);
        }
    }

    private static void SetWindowTitle(Process process, string title)
    {
        process.Refresh();
        if (process.MainWindowHandle != IntPtr.Zero)
        {
            _ = SetWindowText(process.MainWindowHandle, title);
        }
    }

    private static void CloseTitledWindows()
    {
        foreach (string title in new[] { "Server", "Gateway", "Host", "Client" })
        {
            foreach (IntPtr hwnd in FindByTitle(title))
            {
                _ = PostMessage(hwnd, 0x0010, IntPtr.Zero, IntPtr.Zero);
            }
        }
    }

    private static List<IntPtr> FindByTitle(string title)
    {
        List<IntPtr> found = [];
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd))
            {
                return true;
            }

            StringBuilder text = new(512);
            _ = GetWindowText(hwnd, text, text.Capacity);
            if (text.ToString() == title)
            {
                found.Add(hwnd);
            }

            return true;
        }, IntPtr.Zero);
        return found;
    }

    private string RoleDir(string role) => Path.Combine(LiveRoot, role);
    private string RoleDataDir(string role) => Path.Combine(LiveRoot, role + "-data");
    private string RoleExe(string role) => Path.Combine(RoleDir(role), "Godot_v4.5.1-stable_mono_win64.exe");
    private string ServerExe => Path.Combine(LiveRoot, "server", "StS2Relay.Server.exe");
    private string ServerConfigPath => Path.Combine(LiveRoot, "server", "relay-config.json");
    private string GatewayExe => Path.Combine(LiveRoot, "gateway", "StS2Relay.Gateway.exe");

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrWhiteSpace(dir))
        {
            if (File.Exists(Path.Combine(dir, "StS2Relay.sln")))
            {
                return dir;
            }

            dir = Directory.GetParent(dir)?.FullName;
        }

        string cwd = Directory.GetCurrentDirectory();
        if (File.Exists(Path.Combine(cwd, "StS2Relay.sln")))
        {
            return cwd;
        }

        throw new InvalidOperationException("找不到仓库根目录.");
    }

    private static string? HighestVersionDir(string parent, string prefix)
    {
        if (!Directory.Exists(parent))
        {
            return null;
        }

        return Directory.GetDirectories(parent)
            .Where(path => Path.GetFileName(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(path => Version.TryParse(Path.GetFileName(path), out Version? version) ? version : new Version(0, 0))
            .FirstOrDefault();
    }

    private static void CopyIfMissing(string source, string destination)
    {
        if (Directory.Exists(destination))
        {
            return;
        }

        CopyDirectory(source, destination);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(dir.Replace(source, destination));
        }

        foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            string target = file.Replace(source, destination);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetWindowText(IntPtr hWnd, string lpString);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
}
