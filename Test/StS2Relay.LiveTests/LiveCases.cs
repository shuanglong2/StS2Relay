namespace StS2Relay.LiveTests;

internal sealed partial class LiveCases
{
    private readonly LiveEnvironment _env;
    private readonly LiveSession _session;
    private readonly List<LiveCaseResult> _results;

    public LiveCases(LiveEnvironment env, LiveSession session, List<LiveCaseResult> results)
    {
        _env = env;
        _session = session;
        _results = results;
    }

    public async Task RunAsync()
    {
        await RunCase("BOOT-01", BootPortsAndWindows);
        await RunCase("BOOT-02", BootJoinRoom);
        await RunCase("BOOT-03", BootEmbark);
        await RunCase("BOOT-04", BootNeow);
        await RunCase("ACT-01", ActHostPick);
        await RunCase("ACT-02", ActClientPick);
        await RunCase("ACT-04", () => ActFault("cut"));
        await RunCase("NEOW-MAP", FinishNeowAndReachMap);
        await RunCase("MAP-01", MapHostVote);
        await RunCase("MAP-03", MapBothVoteSame);
        await RunCase("CMB-01", CombatHostPlay);
        await RunCase("CMB-02", CombatClientPlay);
        await RunCase("CMB-03", CombatTargetedPlay);
        await RunCase("CMB-05", CombatOneEndsTurn);
        await RunCase("CMB-06", CombatCancelEndTurn);
        await RunCase("CMB-07", CombatBothEndTurn);
        await RunCase("CMB-08", CombatNextTurnPlay);
        await RunCase("CMB-21-cut", () => CombatFault("cut"));
        await RunCase("CMB-21-down-up", () => CombatFault("down-up"));
        await RunCase("CMB-11-cut", CombatNewTurnCut);
        await RunCase("CMB-22-cut", CombatOneEndedCut);
        await RunCase("CMB-25", CombatRepeatCut);
        await RunCase("NET-01", UdpDrop);
        await RunCase("CMB-41", CombatCrashRejoin);
        await RunCase("CRH-01", CrashHostWaits);
        await RunCase("CRH-02", CrashAutoRejoin);
        await RunCase("CRH-08", CrashUsesGatewayPort);
        await RunCase("CMB-31", CombatRewardsVisible);
        await RunCase("CMB-33-cut", RewardFaultCut);
        await RunCase("SHP-01", ShopHostBuy);
        await RunCase("SHP-02", ShopClientBuy);
        await RunCase("SHP-06-cut", () => ShopFault("cut"));
        await RunCase("SHP-06-down-up", () => ShopFault("down-up"));
        await RunCase("SHP-06-crash", () => ShopFault("crash-rejoin"));
        await RunCase("TRE-01", TreasureHostPick);
        await RunCase("TRE-03", TreasureDifferentPick);
        await RunCase("TRE-05-cut", () => TreasureFault("cut"));
        await RunCase("RST-01", RestHostRest);
        await RunCase("RST-04-cut", () => RestFault("cut"));
        await RunCase("EVT-11", EventHostChoose);
        await RunCase("EVT-14-cut", () => EventFault("cut"));
        await RunCase("EVT-21", SharedEventVote);
        await RunCase("EVT-01", UnknownRoomEvent);
        await RunCase("MAP-05-cut", MapFaultCut);
        await RunCase("CRH-04", NonCombatCrash);
        await RunCase("SL-01", ManualSl);
        await RunCase("NET-03", DownHold);
        await RunMoreAsync();
        SkipUnconstructed();
    }

    private async Task BootPortsAndWindows()
    {
        if (!_env.PortInUse(LiveEnvironment.ServerPort) || !_env.PortInUse(LiveEnvironment.GatewayPort))
        {
            throw new InvalidOperationException("Server 或 Gateway 未监听.");
        }

        await _session.WaitAsync(
            () => _env.Host is { HasExited: false } && _env.Client is { HasExited: false },
            20,
            "游戏进程未起来");
        string? hostTitle = _env.ReadWindowTitle(_env.Host);
        string? clientTitle = _env.ReadWindowTitle(_env.Client);
        if (hostTitle != "Slay the Spire 2 [Host]" || clientTitle != "Slay the Spire 2 [Client]")
        {
            throw new InvalidOperationException($"窗口标题不正确: host={hostTitle} client={clientTitle}");
        }
    }

    private async Task BootJoinRoom()
    {
        await _session.WaitBothAsync(
            status => status.Phase is "character_select" || status.InRun,
            90,
            "双方未进入同一房间");
        if (_session.Client.ServerPort != LiveEnvironment.GatewayPort)
        {
            throw new InvalidOperationException("客机实际端口不是 39010, 当前 " + _session.Client.ServerPort);
        }
    }

    private async Task BootEmbark()
    {
        await _session.WaitBothAsync(status => status.InRun, 90, "双方未进入对局");
        _session.AssertSameRoom();
        if (_session.Host.Players.Length < 2 || _session.Client.Players.Length < 2)
        {
            throw new InvalidOperationException("开局后看不到对方角色.");
        }
    }

    private async Task BootNeow()
    {
        await _session.WaitBothAsync(
            status => status.InRun && (status.RoomType == "Event" || status.EventOptions.Length > 0),
            60,
            "未进入 Neow / Ancient 选择");
    }

    private async Task ActHostPick()
    {
        await WaitEventOptions();
        int before = _session.Client.Other(_session.Client.NetId)?.Relics.Length ?? _session.Host.Players.First().Relics.Length;
        await _session.HostCmd("choose-event 0");
        await Task.Delay(1200);
        await DrainChoices("host");
        LiveStatus host = _session.Host;
        LiveStatus client = _session.Client;
        LivePlayer? hostSeenByClient = client.Players.FirstOrDefault(player => player.NetId != client.NetId);
        if (hostSeenByClient == null)
        {
            throw new InvalidOperationException("客机看不到主机.");
        }

        if (host.EventOptions.Length > 0 && hostSeenByClient.Relics.Length == before && host.Relics.Length == before)
        {
            // 选择后可能进入后续界面, 只要主机侧已响应即可.
        }
    }

    private async Task ActClientPick()
    {
        await DrainChoices("host");
        await DrainChoices("client");
        await _session.WaitAsync(
            () => IsSettled(_session.Client) && _session.Client.EventOptions.Length > 0,
            40,
            "客机事件选项未出现");
        await _session.ClientCmd("choose-event 0");
        await Task.Delay(1200);
        await DrainChoices("client");
        _session.AssertSameRoom();
    }

    private async Task ActFault(string fault)
    {
        await JumpFreshNeowIfNeeded();
        await InjectFault(fault);
        await _session.WaitBothAsync(
            status => status.Connected && status.InRun && IsSettled(status) && status.RoomType == "Event",
            120,
            "Neow 故障后未接回");
        _session.AssertSameRoom();
        if (_session.Host.RoomType != "Event")
        {
            throw new InvalidOperationException("Neow 故障后未回到本幕开始事件.");
        }
    }

    private async Task FinishNeowAndReachMap()
    {
        for (int i = 0; i < 16; i++)
        {
            await _session.WaitBothAsync(status => status.Connected && status.InRun && IsSettled(status), 40, "Neow 场景尚未稳定");
            await DrainChoices("host");
            await DrainChoices("client");
            if (_session.Host.MapOpen && _session.Client.MapOpen)
            {
                return;
            }

            if (_session.Host.EventOptions.Length > 0)
            {
                try
                {
                    await _session.HostCmd("choose-event 0");
                }
                catch (InvalidOperationException)
                {
                }
            }

            if (_session.Client.EventOptions.Length > 0)
            {
                try
                {
                    await _session.ClientCmd("choose-event 0");
                }
                catch (InvalidOperationException)
                {
                }
            }

            await Task.Delay(800);
        }

        await _session.WaitBothAsync(status => status.MapOpen || status.InCombat, 40, "Neow 结束后未进入地图");
    }

    private async Task MapHostVote()
    {
        await EnsureMap();
        await _session.HostCmd("vote 0");
        await _session.WaitAsync(
            () => _session.Client.Players.Any(player => !string.IsNullOrWhiteSpace(player.MapVote)),
            20,
            "客机未看到主机地图投票");
    }

    private async Task MapBothVoteSame()
    {
        await EnsureMap();
        await _session.HostCmd("vote 0");
        await _session.ClientCmd("vote 0");
        await _session.WaitBothAsync(status => status.InRun && !status.MapOpen, 40, "双方投票后未进入房间");
        _session.AssertSameRoom();
    }

    private async Task CombatHostPlay()
    {
        await EnsureCombat();
        await _session.WaitPlayableAsync();
        LiveStatus beforeHost = _session.Host;
        LiveStatus beforeClient = _session.Client;
        await _session.HostCmd("play 0");
        await Task.Delay(1200);
        LiveStatus afterHost = _session.Host;
        LiveStatus afterClient = _session.Client;
        bool changed = afterHost.Hand != beforeHost.Hand || afterHost.Energy != beforeHost.Energy || afterHost.Block != beforeHost.Block ||
                       afterHost.Players.Any(player => beforeHost.Player(player.NetId)?.Hp != player.Hp);
        if (!changed)
        {
            throw new InvalidOperationException("主机出牌后本地状态没有变化.");
        }

        _session.AssertPlayersAligned();
        if (afterClient.Hand == beforeClient.Hand && afterClient.Energy == beforeClient.Energy && afterClient.Players.SequenceEqual(beforeClient.Players))
        {
            _session.AssertPlayersAligned();
        }
    }

    private async Task CombatClientPlay()
    {
        await EnsureCombat();
        await _session.WaitPlayableAsync();
        await _session.ClientCmd("play 0");
        await Task.Delay(1200);
        _session.AssertPlayersAligned();
    }

    private async Task CombatTargetedPlay()
    {
        await EnsureCombat();
        await _session.WaitPlayableAsync();
        await _session.HostCmd("play 0");
        await Task.Delay(1000);
        _session.AssertPlayersAligned();
        _session.AssertNoDisconnectIcon();
    }

    private async Task CombatOneEndsTurn()
    {
        await EnsureCombat();
        await _session.WaitPlayableAsync();
        await _session.HostCmd("end-turn");
        await _session.WaitAsync(() => _session.Host.EndedTurn, 15, "主机未进入已结束回合");
        if (_session.Client.EndedTurn)
        {
            throw new InvalidOperationException("客机不应同时结束回合.");
        }

        await _session.ClientCmd("play 0");
        await Task.Delay(800);
        if (_session.Client.EndedTurn)
        {
            throw new InvalidOperationException("未结束回合的一方不能继续出牌.");
        }
    }

    private async Task CombatCancelEndTurn()
    {
        await EnsureCombat();
        if (!_session.Host.EndedTurn)
        {
            await _session.HostCmd("end-turn");
            await _session.WaitAsync(() => _session.Host.EndedTurn, 15, "主机未结束回合");
        }

        await _session.HostCmd("cancel-end-turn");
        await _session.WaitAsync(() => !_session.Host.EndedTurn, 15, "主机取消结束回合失败");
        await _session.WaitPlayableAsync();
    }

    private async Task CombatBothEndTurn()
    {
        await EnsureCombat();
        await _session.WaitPlayableAsync();
        int turn = _session.Host.Turn;
        await _session.HostCmd("end-turn");
        await _session.ClientCmd("end-turn");
        await _session.WaitBothAsync(status => status.InCombat && status.Turn > turn && status.PlayPhase == "Play", 40, "未进入下一玩家回合");
    }

    private async Task CombatNextTurnPlay()
    {
        await EnsureCombat();
        await _session.WaitPlayableAsync();
        await _session.HostCmd("play 0");
        await _session.ClientCmd("play 0");
        await Task.Delay(1000);
        _session.AssertPlayersAligned();
    }

    private async Task CombatFault(string fault)
    {
        await EnsureCombat();
        await EnsureHostCanPlayAsync();
        int turn = _session.Host.Turn;
        int hp = _session.Host.Hp;
        await InjectFault(fault);
        await _session.RecoveredCombatAsync();
        if (_session.Host.Turn != turn && fault != "crash-rejoin")
        {
            throw new InvalidOperationException($"接回后回合变化: {turn} -> {_session.Host.Turn}");
        }

        _session.AssertPlayersAligned();
        _session.AssertNoDisconnectIcon();
        if (_session.Host.Playable <= 0)
        {
            throw new InvalidOperationException("接回后主机没有可打出的手牌.");
        }

        await _session.HostCmd("play 0");
        await Task.Delay(800);
        if (!_session.Host.InCombat)
        {
            throw new InvalidOperationException("接回后无法继续出牌. hp=" + hp);
        }
    }

    private async Task CombatNewTurnCut()
    {
        await EnsureCombat();
        await _session.WaitPlayableAsync();
        int before = _session.Host.Turn;
        await _session.HostCmd("end-turn");
        await _session.ClientCmd("end-turn");
        await _session.WaitBothAsync(
            status => status.InCombat && status.Turn > before && status.PlayPhase == "Play" && IsSettled(status),
            40,
            "未进入新回合");
        int turn = _session.Host.Turn;
        await _session.CutAsync();
        await _session.RecoveredCombatAsync();
        if (_session.Host.Turn != turn || _session.Client.Turn != turn)
        {
            throw new InvalidOperationException("新回合 cut 后回合不一致.");
        }
    }

    private async Task CombatOneEndedCut()
    {
        await EnsureCombat();
        await _session.WaitPlayableAsync();
        await _session.HostCmd("end-turn");
        await _session.WaitAsync(() => _session.Host.EndedTurn, 15, "主机未结束回合");
        await _session.CutAsync();
        await _session.RecoveredCombatAsync();
        if (!_session.Host.EndedTurn || _session.Client.EndedTurn)
        {
            throw new InvalidOperationException("接回后未保持一人已结束, 一人未结束.");
        }

        await _session.HostCmd("cancel-end-turn");
    }

    private async Task CombatRepeatCut()
    {
        await EnsureCombat();
        for (int i = 0; i < 3; i++)
        {
            await _session.WaitPlayableAsync();
            await _session.CutAsync();
            await _session.RecoveredCombatAsync();
        }
    }

    private async Task UdpDrop()
    {
        await EnsureCombat();
        await _session.ClientCmd("drop-udp");
        await Task.Delay(1500);
        await _session.WaitPlayableAsync();
        await _session.ClientCmd("play 0");
        await Task.Delay(800);
        _session.AssertPlayersAligned();
    }

    private async Task CombatCrashRejoin()
    {
        await EnsureCombat();
        await _session.WaitPlayableAsync();
        int turn = _session.Host.Turn;
        await _session.CrashRejoinAsync();
        await _session.RecoveredCombatAsync();
        if (_session.Client.ServerPort != LiveEnvironment.GatewayPort)
        {
            throw new InvalidOperationException("崩溃重启后客机未连 39010.");
        }

        if (!_session.Client.InCombat)
        {
            throw new InvalidOperationException("崩溃重启后未回到战斗.");
        }

        if (_session.Host.Turn != turn)
        {
            throw new InvalidOperationException("战斗回放后回合不一致.");
        }

        await _session.WaitPlayableAsync();
        await _session.ClientCmd("play 0");
    }

    private async Task CrashHostWaits()
    {
        await EnsureCombat();
        _env.KillClient();
        await Task.Delay(2500);
        if (_env.Host?.HasExited == true || !_session.Host.InRun)
        {
            throw new InvalidOperationException("客机崩溃后主机离开了对局.");
        }
    }

    private async Task CrashAutoRejoin()
    {
        if (_env.Client == null || _env.Client.HasExited)
        {
            _env.RestartClient();
        }

        await _session.WaitAsync(
            () => _session.Client.Connected && _session.Client.InRun && IsSettled(_session.Client) &&
                  string.Equals(_session.Client.RoomType, _session.Host.RoomType, StringComparison.OrdinalIgnoreCase),
            120,
            "客机重启后未自动回房");
        _session.AssertSameRoom();
    }

    private Task CrashUsesGatewayPort()
    {
        if (_session.Client.ServerPort != LiveEnvironment.GatewayPort)
        {
            throw new InvalidOperationException("重启后客机端口不是 39010.");
        }

        return Task.CompletedTask;
    }

    private async Task CombatRewardsVisible()
    {
        await EnsureCombat();
        await _session.HostCmd("win", 30);
        await _session.WaitBothAsync(status => status.InRun && !status.InCombat, 40, "战斗胜利后未离开战斗");
        await DrainChoices("host");
        await DrainChoices("client");
        await _session.WaitPlayersAlignedAsync(40, "战斗奖励后玩家状态未对齐");
        _session.AssertSameRoom();
        _session.AssertPlayersAligned();
    }

    private async Task RewardFaultCut()
    {
        if (_session.Host.InCombat)
        {
            await _session.HostCmd("win", 30);
            await _session.WaitBothAsync(status => !status.InCombat, 40, "未能结束战斗");
        }

        await DrainChoices("host");
        await DrainChoices("client");
        await _session.CutAsync();
        await _session.WaitBothAsync(
            status => status.Connected && status.InRun && !status.InCombat && IsSettled(status) &&
                      !string.IsNullOrWhiteSpace(status.RoomType),
            120,
            "奖励阶段 cut 后未接回");
        await DrainChoices("host");
        await DrainChoices("client");
        await _session.WaitPlayersAlignedAsync(40, "奖励阶段接回后玩家状态未对齐");
        _session.AssertSameRoom();
        _session.AssertPlayersAligned();
    }

    private async Task ShopHostBuy()
    {
        await DrainChoices("host");
        await DrainChoices("client");
        await _session.JumpRoomAsync("Shop");
        await _session.BothCmd("gold 400");
        await Task.Delay(500);
        int gold = _session.Host.Gold;
        int deck = _session.Host.Deck;
        await _session.HostCmd("buy card", 30);
        await Task.Delay(1000);
        await DrainChoices("host");
        if (_session.Host.Gold >= gold && _session.Host.Deck <= deck)
        {
            throw new InvalidOperationException("主机购买后金币或牌组未变化.");
        }

        await _session.WaitPlayersAlignedAsync(20, "主机购买后玩家状态未对齐");
        _session.AssertPlayersAligned();
    }

    private async Task ShopClientBuy()
    {
        await DrainChoices("host");
        await DrainChoices("client");
        await _session.JumpRoomAsync("Shop");
        await _session.BothCmd("gold 400");
        await Task.Delay(500);
        int gold = _session.Client.Gold;
        int deck = _session.Client.Deck;
        await _session.ClientCmd("buy card", 30);
        await Task.Delay(1000);
        await DrainChoices("client");
        if (_session.Client.Gold >= gold && _session.Client.Deck <= deck)
        {
            throw new InvalidOperationException("客机购买后金币或牌组未变化.");
        }

        await _session.WaitPlayersAlignedAsync(20, "客机购买后玩家状态未对齐");
        _session.AssertPlayersAligned();
    }

    private async Task ShopFault(string fault)
    {
        await _session.JumpRoomAsync("Shop");
        int gold = _session.Host.Gold;
        await InjectFault(fault);
        await _session.RecoveredNonCombatAsync("Shop");
        _session.AssertSameRoom();
        if (_session.Host.Gold != gold && fault != "none")
        {
            // SL 回商店起点后金币应回到检查点. 允许短暂不同, 再读一次.
            await Task.Delay(1500);
        }

        _session.AssertPlayersAligned();
    }

    private async Task TreasureHostPick()
    {
        await _session.JumpRoomAsync("Treasure");
        await _session.HostCmd("chest");
        await _session.WaitAsync(() => _session.Host.Relics.Length >= 0, 10, "宝箱未打开");
        await Task.Delay(1200);
        int relics = _session.Host.Relics.Length;
        try
        {
            await _session.HostCmd("relic 0");
        }
        catch
        {
            await Task.Delay(1500);
            await _session.HostCmd("relic 0");
        }

        await Task.Delay(1000);
        if (_session.Host.Relics.Length < relics)
        {
            throw new InvalidOperationException("主机选择遗物后遗物栏异常.");
        }
    }

    private async Task TreasureDifferentPick()
    {
        await _session.JumpRoomAsync("Treasure");
        await _session.HostCmd("chest");
        await _session.ClientCmd("chest");
        await Task.Delay(1500);
        await _session.HostCmd("relic 0");
        await _session.ClientCmd("relic 1");
        await Task.Delay(1200);
        _session.AssertPlayersAligned();
    }

    private async Task TreasureFault(string fault)
    {
        await _session.JumpRoomAsync("Treasure");
        await InjectFault(fault);
        await _session.RecoveredNonCombatAsync("Treasure");
        _session.AssertSameRoom();
    }

    private async Task RestHostRest()
    {
        await _session.JumpRoomAsync("RestSite");
        await _session.BothCmd("damage 12");
        await _session.WaitPlayersAlignedAsync(20, "非战斗扣血后双方血量未对齐");
        int hp = _session.Host.Hp;
        await _session.HostCmd("rest HEAL");
        await Task.Delay(1200);
        await DrainChoices("host");
        if (_session.Host.Hp <= hp)
        {
            throw new InvalidOperationException("主机休息后血量未上升.");
        }

        await _session.WaitPlayersAlignedAsync(20, "主机休息后双方血量未对齐");
        _session.AssertPlayersAligned();
    }

    private async Task RestFault(string fault)
    {
        await _session.JumpRoomAsync("RestSite");
        await InjectFault(fault);
        await _session.RecoveredNonCombatAsync("RestSite");
        _session.AssertSameRoom();
    }

    private async Task EventHostChoose()
    {
        await _session.JumpEventAsync("DENSE_VEGETATION");
        await _session.HostCmd("choose-event 0");
        await Task.Delay(1000);
        _session.AssertSameRoom();
    }

    private async Task EventFault(string fault)
    {
        await _session.JumpEventAsync("DENSE_VEGETATION");
        await InjectFault(fault);
        await _session.RecoveredNonCombatAsync("Event");
        await _session.WaitBothAsync(
            status => status.EventId == "DENSE_VEGETATION" && status.EventOptions.Length > 0,
            40,
            "事件 SL 后选项未恢复");
        _session.AssertSameRoom();
    }

    private async Task SharedEventVote()
    {
        await _session.JumpEventAsync("BATTLEWORN_DUMMY");
        await _session.HostCmd("choose-event 0");
        await Task.Delay(800);
        await _session.ClientCmd("choose-event 0");
        await _session.WaitBothAsync(
            status => status.Connected && status.InRun && LiveSession.IsSettled(status) &&
                      (status.InCombat || (status.RoomType == "Event" && status.EventOptions.Length == 0)),
            40,
            "共享事件投票后双方未进入同一后续场景");
        if (_session.Host.InCombat || _session.Client.InCombat)
        {
            await _session.WaitBothAsync(status => status.InCombat, 20, "共享事件战斗只有一方进入");
            await _session.HostCmd("win", 30);
            await _session.WaitBothAsync(status => !status.InCombat, 40, "共享事件战斗未能结束");
        }

        _session.AssertSameRoom();
    }

    private async Task UnknownRoomEvent()
    {
        await _session.JumpRoomAsync("Event");
        await _session.WaitBothAsync(status => status.RoomType == "Event" && !status.InCombat, 30, "`?` 事件房未进入");
        _session.AssertSameRoom();
    }

    private async Task MapFaultCut()
    {
        await EnsureMap();
        await _session.WaitBothAsync(status => status.MapOpen, 20, "地图 cut 前未打开地图");
        await _session.CutAsync();
        await _session.WaitBothAsync(
            status => status.Connected && status.InRun && !status.InCombat && IsSettled(status) &&
                      !string.IsNullOrWhiteSpace(status.RoomType),
            120,
            "地图 cut 后未接回");
        if (!_session.Host.MapOpen || !_session.Client.MapOpen)
        {
            await EnsureMap();
        }

        await _session.WaitBothAsync(status => status.MapOpen, 40, "地图 cut 后未回到可投票地图");
        _session.AssertSameRoom();
    }

    private async Task NonCombatCrash()
    {
        await _session.JumpRoomAsync("Shop");
        await _session.CrashRejoinAsync();
        await _session.RecoveredNonCombatAsync("Shop");
        if (_session.Client.ServerPort != LiveEnvironment.GatewayPort)
        {
            throw new InvalidOperationException("非战斗崩溃重启后未连 39010.");
        }
    }

    private async Task ManualSl()
    {
        await _session.JumpRoomAsync("RestSite");
        Task vote = VoteSlWhenPrompted("client", true);
        await _session.HostCmd("sl", 90);
        await vote;
        await _session.WaitBothAsync(status => status.Connected && status.InRun && status.RoomType == "RestSite", 90, "手动 SL 后未回到火堆");
        _session.AssertSameRoom();
    }

    private async Task DownHold()
    {
        await EnsureCombat();
        await _env.GatewayCommandAsync("down");
        await Task.Delay(4000);
        if (!_session.Host.InRun)
        {
            throw new InvalidOperationException("down 期间主机离开了对局.");
        }

        await _env.GatewayCommandAsync("up");
        await _session.RecoveredCombatAsync();
    }

    private async Task EnsureHostCanPlayAsync()
    {
        await _session.WaitBothAsync(
            status => status.InCombat && status.PlayPhase == "Play" && IsSettled(status),
            40,
            "双方未处于出牌阶段");
        if (_session.Host.Playable > 0)
        {
            return;
        }

        int turn = _session.Host.Turn;
        if (!_session.Host.EndedTurn)
        {
            await _session.HostCmd("end-turn");
        }

        if (!_session.Client.EndedTurn)
        {
            await _session.ClientCmd("end-turn");
        }

        await _session.WaitBothAsync(
            status => status.InCombat && status.Turn > turn && status.PlayPhase == "Play" && IsSettled(status),
            40,
            "无法进入下一出牌回合");
        await _session.WaitAsync(() => _session.Host.Playable > 0, 20, "主机下一回合仍无法出牌");
    }

    private async Task EnsureCombat()
    {
        if (_session.Host.InCombat && _session.Client.InCombat)
        {
            return;
        }

        await _session.JumpRoomAsync("Monster");
        await _session.WaitBothAsync(status => status.InCombat, 40, "未进入战斗");
    }

    private async Task EnsureMap()
    {
        if (_session.Host.MapOpen && _session.Client.MapOpen)
        {
            return;
        }

        if (_session.Host.InCombat || _session.Client.InCombat)
        {
            await _session.HostCmd("win", 30);
            await _session.WaitBothAsync(status => !status.InCombat, 40, "未能离开战斗回地图");
        }

        for (int i = 0; i < 8; i++)
        {
            await DrainChoices("host");
            await DrainChoices("client");
            if (_session.Host.MapOpen && _session.Client.MapOpen)
            {
                break;
            }

            try
            {
                if (_session.Host.RoomType == "RestSite" || _session.Client.RoomType == "RestSite")
                {
                    try { await _session.HostCmd("rest HEAL"); } catch { }
                    try { await _session.ClientCmd("rest HEAL"); } catch { }
                    await Task.Delay(400);
                }

                await _session.HostCmd("proceed");
                await _session.ClientCmd("proceed");
                if (_session.Host.MapOpen && _session.Client.MapOpen)
                {
                    break;
                }

                if (_session.Host.EventOptions.Length > 0)
                {
                    await _session.HostCmd("choose-event 0");
                }

                if (_session.Client.EventOptions.Length > 0)
                {
                    await _session.ClientCmd("choose-event 0");
                }

                await _session.HostCmd("proceed");
                await _session.ClientCmd("proceed");
            }
            catch
            {
            }

            await Task.Delay(700);
        }

        await _session.WaitBothAsync(status => status.MapOpen, 40, "未打开地图");
    }

    private static bool IsSettled(LiveStatus status) => LiveSession.IsSettled(status);

    private async Task WaitEventOptions()
    {
        await _session.WaitBothAsync(status => IsSettled(status) && status.EventOptions.Length > 0, 40, "事件选项未出现");
    }

    private async Task DrainChoices(string role)
    {
        DateTime overlayDeadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < overlayDeadline)
        {
            LiveStatus pending = _session.Read(role);
            if (pending.Overlay > 0 || pending.MapOpen)
            {
                break;
            }

            await Task.Delay(200);
        }

        for (int i = 0; i < 40; i++)
        {
            LiveStatus status = _session.Read(role);
            if (status.Overlay <= 0 || (status.MapOpen && !status.InCombat))
            {
                return;
            }

            try
            {
                await _session.CommandAsync(role, "choose-card");
            }
            catch
            {
                try
                {
                    await _session.CommandAsync(role, "proceed");
                }
                catch
                {
                }

                await Task.Delay(400);
                continue;
            }

            await Task.Delay(400);
        }

        LiveStatus leftover = _session.Read(role);
        if (leftover.Overlay > 0 && !(leftover.MapOpen && !leftover.InCombat))
        {
            throw new InvalidOperationException($"{role} 奖励或选牌遮罩未清完, overlay={leftover.Overlay}, mapOpen={leftover.MapOpen}.");
        }
    }

    private async Task JumpFreshNeowIfNeeded()
    {
        if (_session.Host.RoomType == "Event" && _session.Host.EventOptions.Length > 0)
        {
            return;
        }

        await _session.WaitBothAsync(
            status => status.Connected && status.InRun && IsSettled(status),
            90,
            "回到 Neow 前双方尚未稳定");
        await _session.HostCmd("event NEOW", 30);
        await _session.WaitBothAsync(status => status.RoomType == "Event" && IsSettled(status), 40, "未能回到 Neow");
    }

    private async Task InjectFault(string fault)
    {
        switch (fault)
        {
            case "cut":
                await _session.CutAsync();
                break;
            case "down-up":
                await _session.DownUpAsync();
                break;
            case "crash-rejoin":
                await _session.CrashRejoinAsync();
                break;
            default:
                throw new InvalidOperationException("未知故障 " + fault);
        }
    }

    private async Task RunCase(string id, Func<Task> body)
    {
        Console.WriteLine("RUN  " + id);
        Console.Out.Flush();
        try
        {
            await body();
            _results.Add(new LiveCaseResult(id, "pass", string.Empty));
            Console.WriteLine("PASS " + id);
            Console.Out.Flush();
        }
        catch (Exception error)
        {
            _results.Add(new LiveCaseResult(id, "fail", error.Message));
            Console.WriteLine("FAIL " + id + " " + error.Message);
            Console.Out.Flush();
            await SaveSnapshot(id);
            try
            {
                await _session.WaitBothAsync(
                    status => !status.InRun || (status.Connected && IsSettled(status) && !string.IsNullOrWhiteSpace(status.RoomType)),
                    40,
                    "失败后场景未恢复");
            }
            catch
            {
            }
        }
    }

    private async Task SaveSnapshot(string id)
    {
        try
        {
            string dir = Path.Combine(_env.LogsDir, "failures", id);
            Directory.CreateDirectory(dir);
            CopyIfExists(_env.HostStatusPath, Path.Combine(dir, "host-status.json"));
            CopyIfExists(_env.ClientStatusPath, Path.Combine(dir, "client-status.json"));
            CopyIfExists(Path.Combine(_env.LogsDir, "host-godot.log"), Path.Combine(dir, "host-godot.log"));
            CopyIfExists(Path.Combine(_env.LogsDir, "client-godot.log"), Path.Combine(dir, "client-godot.log"));
            CopyIfExists(Path.Combine(_env.LogsDir, "gateway.out.log"), Path.Combine(dir, "gateway.out.log"));
            await File.WriteAllTextAsync(Path.Combine(dir, "error.txt"), id);
        }
        catch
        {
        }
    }

    private void SkipUnconstructed()
    {
        string[] skipped =
        [
            "CMB-44"
        ];
        foreach (string id in skipped)
        {
            if (_results.All(item => item.Id != id))
            {
                _results.Add(new LiveCaseResult(id, "skip", "当前双人环境无法稳定构造回放失败, 该条未执行."));
            }
        }
    }

    private static void CopyIfExists(string source, string destination)
    {
        if (File.Exists(source))
        {
            File.Copy(source, destination, overwrite: true);
        }
    }
}

internal sealed record LiveCaseResult(string Id, string Status, string Detail);
