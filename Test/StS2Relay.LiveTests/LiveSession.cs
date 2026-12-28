namespace StS2Relay.LiveTests;

internal sealed class LiveSession
{
    private readonly LiveEnvironment _env;
    private int _seq;

    public LiveSession(LiveEnvironment env)
    {
        _env = env;
    }

    public LiveStatus Host => Read("host");
    public LiveStatus Client => Read("client");

    public LiveStatus Read(string role)
    {
        string path = role == "host" ? _env.HostStatusPath : _env.ClientStatusPath;
        return LiveStatus.TryRead(path) ?? new LiveStatus { Role = role };
    }

    public async Task WaitAsync(Func<bool> predicate, int timeoutSeconds, string message)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate())
            {
                return;
            }

            await Task.Delay(300);
        }

        throw new TimeoutException(message + " | host=" + Describe(Host) + " | client=" + Describe(Client));
    }

    public Task WaitBothAsync(Func<LiveStatus, bool> predicate, int timeoutSeconds, string message) =>
        WaitAsync(() => predicate(Host) && predicate(Client), timeoutSeconds, message);

    public async Task CommandAsync(string role, string command, int timeoutSeconds = 20)
    {
        string seq = Interlocked.Increment(ref _seq).ToString();
        string path = role == "host" ? _env.HostCmdPath : _env.ClientCmdPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await WriteCommandAsync(path, seq + " " + command);
        await WaitAsync(
            () =>
            {
                LiveStatus status = Read(role);
                return status.LastCmdSeq == seq;
            },
            timeoutSeconds,
            role + " 未完成指令 " + command);
        LiveStatus done = Read(role);
        if (!done.LastCmdOk && string.IsNullOrWhiteSpace(done.LastCmdError))
        {
            await Task.Delay(200);
            done = Read(role);
        }

        if (!done.LastCmdOk)
        {
            throw new InvalidOperationException(role + " 指令失败 " + command + ": " + done.LastCmdError);
        }
    }

    private static async Task WriteCommandAsync(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        for (int i = 0; i < 20; i++)
        {
            try
            {
                await using FileStream stream = new(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
                await using StreamWriter writer = new(stream);
                await writer.WriteAsync(content);
                return;
            }
            catch (IOException) when (i < 19)
            {
                await Task.Delay(50);
            }
        }

        await File.WriteAllTextAsync(path, content);
    }

    public Task HostCmd(string command, int timeoutSeconds = 20) => CommandAsync("host", command, timeoutSeconds);

    public Task ClientCmd(string command, int timeoutSeconds = 20) => CommandAsync("client", command, timeoutSeconds);

    public async Task BothCmd(string command, int timeoutSeconds = 20)
    {
        await HostCmd(command, timeoutSeconds);
        await ClientCmd(command, timeoutSeconds);
    }

    public async Task JumpRoomAsync(string roomType)
    {
        if (Host.InCombat || Client.InCombat)
        {
            await HostCmd("win", 30);
            await WaitBothAsync(status => !status.InCombat, 40, "跳房前未能离开战斗");
        }

        await WaitBothAsync(
            status => status.Connected && status.InRun && !status.InCombat && IsSettled(status) &&
                      !status.TeammateDisconnected,
            90,
            "跳房前双方尚未稳定");
        await WaitAsync(
            () => Host.RoomType.Equals(Client.RoomType, StringComparison.OrdinalIgnoreCase),
            30,
            "跳房前双方房间不一致");
        if (Host.RoomType.Equals(roomType, StringComparison.OrdinalIgnoreCase) ||
            Client.RoomType.Equals(roomType, StringComparison.OrdinalIgnoreCase))
        {
            await LeaveRoomAsync();
        }

        await HostCmd("room " + roomType, 60);
        await WaitBothAsync(
            status => status.Connected && status.InRun && IsSettled(status) &&
                      !status.TeammateDisconnected &&
                      status.RoomType.Equals(roomType, StringComparison.OrdinalIgnoreCase),
            45,
            "双方未进入房间 " + roomType);
        await Task.Delay(800);
    }

    public async Task LeaveRoomAsync()
    {
        for (int i = 0; i < 6; i++)
        {
            if (Host.MapOpen && Client.MapOpen)
            {
                return;
            }

            try
            {
                await HostCmd("proceed");
            }
            catch
            {
            }

            try
            {
                await ClientCmd("proceed");
            }
            catch
            {
            }

            await Task.Delay(500);
        }

        if (Host.MapOpen && Client.MapOpen)
        {
            return;
        }

        await HostCmd("room Monster", 60);
        await WaitBothAsync(status => status.InCombat, 40, "离开当前房间时未能进入过渡战斗");
        await HostCmd("win", 30);
        await WaitBothAsync(status => !status.InCombat, 40, "过渡战斗未能结束");
        for (int i = 0; i < 8; i++)
        {
            try
            {
                await HostCmd("proceed");
            }
            catch
            {
            }

            try
            {
                await ClientCmd("proceed");
            }
            catch
            {
            }

            await Task.Delay(400);
            if (Host.MapOpen && Client.MapOpen)
            {
                return;
            }
        }
    }

    public async Task JumpEventAsync(string eventId)
    {
        if (Host.InCombat || Client.InCombat)
        {
            await HostCmd("win", 30);
            await WaitBothAsync(status => !status.InCombat, 40, "跳事件前未能离开战斗");
        }

        await WaitBothAsync(
            status => status.Connected && status.InRun && !status.InCombat && IsSettled(status) &&
                      !status.TeammateDisconnected,
            90,
            "跳事件前双方尚未稳定");
        await HostCmd("event " + eventId, 30);
        await WaitBothAsync(
            status => status.InRun &&
                      !status.InCombat &&
                      status.Overlay <= 0 &&
                      status.RoomType == "Event" &&
                      status.EventId.Equals(eventId, StringComparison.OrdinalIgnoreCase) &&
                      IsSettled(status) &&
                      !status.TeammateDisconnected &&
                      (eventId.Equals("FAKE_MERCHANT", StringComparison.OrdinalIgnoreCase) ||
                       status.EventOptions.Any(option =>
                           option.StartsWith(eventId, StringComparison.OrdinalIgnoreCase))),
            60,
            "双方未进入事件 " + eventId);
    }

    public async Task WaitPlayableAsync()
    {
        await WaitBothAsync(
            status => status.InCombat && status.PlayPhase == "Play" && status.Hand > 0 && IsSettled(status),
            40,
            "双方未进入可出牌阶段");
    }

    public async Task RecoveredCombatAsync()
    {
        await WaitBothAsync(
            status => status.Connected && status.InCombat && !status.TeammateDisconnected && IsSettled(status) &&
                      status.PlayPhase == "Play" && status.Hand > 0,
            90,
            "战斗接回失败");
    }

    public async Task RecoveredNonCombatAsync(string roomType)
    {
        await WaitBothAsync(
            status => status.Connected && status.InRun && !status.InCombat && IsSettled(status) &&
                      !status.TeammateDisconnected &&
                      status.RoomType.Equals(roomType, StringComparison.OrdinalIgnoreCase),
            120,
            "非战斗接回失败, 期望房间 " + roomType);
        await WaitPlayersAlignedAsync(40, "非战斗接回后玩家状态未对齐");
    }

    public async Task CutAsync()
    {
        await _env.GatewayCommandAsync("cut");
        DateTime deadline = DateTime.UtcNow.AddSeconds(12);
        while (DateTime.UtcNow < deadline)
        {
            if (!Client.Connected || Host.TeammateDisconnected || Client.TeammateDisconnected)
            {
                return;
            }

            await Task.Delay(200);
        }
    }

    public async Task DownUpAsync(int holdSeconds = 4)
    {
        await _env.GatewayCommandAsync("down");
        await Task.Delay(holdSeconds * 1000);
        await _env.GatewayCommandAsync("up");
        await Task.Delay(800);
    }

    public async Task CrashRejoinAsync()
    {
        _env.KillClient();
        await Task.Delay(1500);
        _env.RestartClient();
        await WaitAsync(
            () => _env.Client is { HasExited: false } &&
                  (Client.Connected || Client.InRun || Client.Phase is "join" or "character_select" or "run" or "combat" or "event" or "shop" or "treasure" or "rest" or "map"),
            90,
            "客机重启后没有状态");
    }

    public void AssertSameRoom()
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(12);
        LiveStatus host = Host;
        LiveStatus client = Client;
        while (DateTime.UtcNow < deadline)
        {
            host = Host;
            client = Client;
            if (host.InRun && client.InRun &&
                !string.IsNullOrWhiteSpace(host.RoomType) &&
                !string.IsNullOrWhiteSpace(client.RoomType) &&
                string.Equals(host.RoomType, client.RoomType, StringComparison.OrdinalIgnoreCase) &&
                host.Act == client.Act)
            {
                return;
            }

            Thread.Sleep(250);
        }

        if (!host.InRun || !client.InRun)
        {
            throw new InvalidOperationException("有一方不在局里.");
        }

        if (!string.Equals(host.RoomType, client.RoomType, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"房间不一致: host={host.RoomType} client={client.RoomType}");
        }

        if (host.Act != client.Act)
        {
            throw new InvalidOperationException($"幕数不一致: host={host.Act} client={client.Act}");
        }
    }

    public bool PlayersAligned()
    {
        LiveStatus host = Host;
        LiveStatus client = Client;
        if (host.Players.Length < 2 || client.Players.Length < 2)
        {
            return false;
        }

        foreach (LivePlayer hostPlayer in host.Players)
        {
            LivePlayer? clientPlayer = client.Player(hostPlayer.NetId);
            if (clientPlayer == null ||
                hostPlayer.Hp != clientPlayer.Hp ||
                hostPlayer.Gold != clientPlayer.Gold ||
                hostPlayer.Deck != clientPlayer.Deck)
            {
                return false;
            }
        }

        return true;
    }

    public Task WaitPlayersAlignedAsync(int timeoutSeconds, string message) =>
        WaitAsync(PlayersAligned, timeoutSeconds, message);

    public void AssertPlayersAligned()
    {
        LiveStatus host = Host;
        LiveStatus client = Client;
        if (host.Players.Length < 2 || client.Players.Length < 2)
        {
            throw new InvalidOperationException("玩家列表不足两人.");
        }

        foreach (LivePlayer hostPlayer in host.Players)
        {
            LivePlayer? clientPlayer = client.Player(hostPlayer.NetId);
            if (clientPlayer == null)
            {
                throw new InvalidOperationException("客机看不到玩家 " + hostPlayer.NetId);
            }

            if (hostPlayer.Hp != clientPlayer.Hp || hostPlayer.Gold != clientPlayer.Gold || hostPlayer.Deck != clientPlayer.Deck)
            {
                throw new InvalidOperationException(
                    $"玩家 {hostPlayer.NetId} 状态不一致: host hp/gold/deck={hostPlayer.Hp}/{hostPlayer.Gold}/{hostPlayer.Deck} client={clientPlayer.Hp}/{clientPlayer.Gold}/{clientPlayer.Deck}");
            }
        }
    }

    public void AssertNoDisconnectIcon()
    {
        if (Host.TeammateDisconnected || Client.TeammateDisconnected)
        {
            throw new InvalidOperationException("仍显示掉线图标.");
        }
    }

    public static bool IsSettled(LiveStatus status) =>
        string.IsNullOrWhiteSpace(status.Hold) || status.Hold == "None";

    public static string Describe(LiveStatus status) =>
        $"{status.Role} phase={status.Phase} room={status.RoomType} combat={status.InCombat} connected={status.Connected} hp={status.Hp} gold={status.Gold} turn={status.Turn} hold={status.Hold} port={status.ServerPort}";
}
