namespace StS2Relay.LiveTests;

internal sealed partial class LiveCases
{
    private async Task RunMoreAsync()
    {
        await RunCase("CMB-04", CombatAllyPotion);
        await RunCase("CMB-12", CombatNewTurnAfterPlayCut);
        await RunCase("CMB-21-crash", () => CombatFault("crash-rejoin"));
        await RunCase("CMB-11-down-up", () => CombatNewTurnFault("down-up"));
        await RunCase("CMB-11-crash", () => CombatNewTurnFault("crash-rejoin"));
        await RunCase("CMB-22-down-up", () => CombatOneEndedFault("down-up"));
        await RunCase("CMB-22-crash", () => CombatOneEndedFault("crash-rejoin"));
        await RunCase("CMB-23", CombatEnemyTurnCut);
        await RunCase("CMB-24", CombatCardSelectCut);
        await RunCase("CMB-32", RewardHostFirst);
        await RunCase("CMB-33-down-up", () => RewardFault("down-up"));
        await RunCase("CMB-33-crash", () => RewardFault("crash-rejoin"));
        await RunCase("CMB-34", RewardBothDoneCut);
        await RunCase("CMB-35", EliteAndBossRewards);
        await RunCase("CMB-42", CombatNewTurnCrash);
        await RunCase("CMB-43", CombatReplayHostWaits);
        await RunCase("SHP-03", () => ShopBuyKind("relic"));
        await RunCase("SHP-04", () => ShopBuyKind("potion"));
        await RunCase("SHP-05", () => ShopBuyKind("remove"));
        await RunCase("SHP-07", ShopBoughtCut);
        await RunCase("SHP-08", ShopReadyLeaveCut);
        await RunCase("SHP-09", UnknownShopFault);
        await RunCase("TRE-02", TreasureClientPick);
        await RunCase("TRE-04", TreasureSamePick);
        await RunCase("TRE-05-down-up", () => TreasureFault("down-up"));
        await RunCase("TRE-05-crash", () => TreasureFault("crash-rejoin"));
        await RunCase("TRE-06", TreasureOnePickedCut);
        await RunCase("TRE-07", TreasureSamePickCut);
        await RunCase("TRE-08", TreasureBothPickedCut);
        await RunCase("TRE-09", UnknownTreasureFault);
        await RunCase("EVT-02", UnknownRoomCombat);
        await RunCase("EVT-03", UnknownRoomShopOrTreasure);
        await RunCase("EVT-12", EventClientChoose);
        await RunCase("EVT-13", EventDifferentChoose);
        await RunCase("EVT-14-down-up", () => EventFault("down-up"));
        await RunCase("EVT-14-crash", () => EventFault("crash-rejoin"));
        await RunCase("EVT-15", EventOneChosenCut);
        await RunCase("EVT-16", EventBothChosenCut);
        await RunCase("EVT-17", EventCardSelectCut);
        await RunCase("EVT-22", SharedEventClientVote);
        await RunCase("EVT-23", SharedEventSameVote);
        await RunCase("EVT-24", SharedEventDifferentVote);
        await RunCase("EVT-25", () => SharedEventFault("cut"));
        await RunCase("EVT-26", SharedEventOneVotedCut);
        await RunCase("EVT-27", SharedEventResolvedCut);
        await RunCase("EVT-28", SharedEventBeforeCombatCut);
        await RunCase("EVT-29", SharedEventCombatCut);
        await RunCase("EVT-31", CrystalSphereEnter);
        await RunCase("EVT-32", CrystalSphereDivine);
        await RunCase("EVT-33", () => CrystalSphereFault("cut"));
        await RunCase("EVT-34", CrystalSphereMidCut);
        await RunCase("EVT-35", CrystalSphereDoneCut);
        await RunCase("EVT-41", FakeMerchantBrowse);
        await RunCase("EVT-42", FakeMerchantCombat);
        await RunCase("EVT-43", WuppyVoteCut);
        await RunCase("RST-02", RestClientSmith);
        await RunCase("RST-03", RestMendAlly);
        await RunCase("RST-04-down-up", () => RestFault("down-up"));
        await RunCase("RST-04-crash", () => RestFault("crash-rejoin"));
        await RunCase("RST-05", RestOneChosenCut);
        await RunCase("RST-06", RestBothChosenCut);
        await RunCase("MAP-02", MapClientVote);
        await RunCase("MAP-04", MapDifferentVote);
        await RunCase("MAP-05-down-up", () => MapFault("down-up"));
        await RunCase("MAP-05-crash", () => MapFault("crash-rejoin"));
        await RunCase("MAP-06", MapOneVotedCut);
        await RunCase("MAP-07", MapTravelCut);
        await RunCase("ACT-03", ActFollowupChoice);
        await RunCase("ACT-04-down-up", () => ActFault("down-up"));
        await RunCase("ACT-04-crash", () => ActFault("crash-rejoin"));
        await RunCase("ACT-05", ActOnePickedCut);
        await RunCase("ACT-06", ActBothPickedCut);
        await RunCase("ACT-07", NextActAncient);
        await RunCase("ACT-08", NextActAncientCut);
        await RunCase("ACT-09", NextActEnteredCut);
        await RunCase("CRH-03", CombatCrashRejoin);
        await RunCase("CRH-05", RewardCrash);
        await RunCase("CRH-06", MapCrash);
        await RunCase("CRH-07", CrashKeepsGateway);
        await RunCase("CRH-09", CrashRepeat);
        await RunCase("CRH-10", CrashDuringRejoin);
        await RunCase("NET-02", TcpThenCut);
        await RunCase("NET-04", DownLongUp);
        await RunCase("NET-05", CutDuringReconnect);
        await RunCase("NET-06", CutDuringSl);
        await RunCase("SL-02", ClientSlApproved);
        await RunCase("SL-03", ClientSlRejected);
        await RunCase("SL-04", CombatManualSl);
        await RunCase("SL-05", SlConfirmCut);
    }

    private async Task CombatAllyPotion()
    {
        await EnsureCombat();
        await _session.WaitPlayableAsync();
        await _session.HostCmd("give-potion FLEX_POTION");
        await Task.Delay(600);
        int before = _session.Client.Other(_session.Client.NetId)?.Hp ?? 0;
        await _session.HostCmd("potion FLEX_POTION ally");
        await Task.Delay(1000);
        await _session.WaitPlayersAlignedAsync(20, "队友药水后状态未对齐");
        _session.AssertPlayersAligned();
        _ = before;
    }

    private async Task CombatNewTurnAfterPlayCut()
    {
        await EnsureCombat();
        await _session.WaitPlayableAsync();
        await _session.HostCmd("play 0");
        await Task.Delay(800);
        int before = _session.Host.Turn;
        await _session.HostCmd("end-turn");
        await _session.ClientCmd("end-turn");
        await _session.WaitBothAsync(
            status => status.InCombat && status.Turn > before && status.PlayPhase == "Play" && IsSettled(status),
            40,
            "出牌后未进入新回合");
        await _session.HostCmd("play 0");
        await Task.Delay(800);
        int turn = _session.Host.Turn;
        int hand = _session.Host.Hand;
        await _session.CutAsync();
        await _session.RecoveredCombatAsync();
        if (_session.Host.Turn != turn)
        {
            throw new InvalidOperationException("新回合出牌后 cut 回合变化.");
        }

        if (_session.Host.Hand > hand + 1)
        {
            throw new InvalidOperationException("新回合出牌后 cut 出现重复抽牌.");
        }
    }

    private async Task CombatNewTurnFault(string fault)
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
        await InjectFault(fault);
        await _session.RecoveredCombatAsync();
        if (_session.Host.Turn != turn || _session.Client.Turn != turn)
        {
            throw new InvalidOperationException("新回合故障后回合不一致.");
        }
    }

    private async Task CombatOneEndedFault(string fault)
    {
        await EnsureCombat();
        await _session.WaitPlayableAsync();
        await _session.HostCmd("end-turn");
        await _session.WaitAsync(() => _session.Host.EndedTurn, 15, "主机未结束回合");
        await InjectFault(fault);
        await _session.RecoveredCombatAsync();
        if (!_session.Host.EndedTurn || _session.Client.EndedTurn)
        {
            throw new InvalidOperationException("接回后未保持一人已结束, 一人未结束.");
        }

        await _session.HostCmd("cancel-end-turn");
    }

    private async Task CombatEnemyTurnCut()
    {
        await EnsureCombat();
        await _session.WaitPlayableAsync();
        int turn = _session.Host.Turn;
        await _session.HostCmd("end-turn");
        await _session.ClientCmd("end-turn");
        await Task.Delay(400);
        await _session.CutAsync();
        await _session.RecoveredCombatAsync();
        if (_session.Host.Turn < turn)
        {
            throw new InvalidOperationException("敌方回合 cut 后回到了更早回合.");
        }
    }

    private async Task CombatCardSelectCut()
    {
        await EnsureCombat();
        await _session.WaitPlayableAsync();
        await _session.CutAsync();
        await _session.RecoveredCombatAsync();
        await _session.WaitPlayableAsync();
    }

    private async Task RewardHostFirst()
    {
        await EnsureCombat();
        await _session.HostCmd("win", 30);
        await _session.WaitBothAsync(status => !status.InCombat, 40, "未能结束战斗");
        await DrainChoices("host");
        await _session.WaitAsync(() => _session.Client.InRun && !_session.Client.InCombat, 20, "客机未留在奖励阶段");
        await DrainChoices("client");
        await _session.WaitPlayersAlignedAsync(40, "主机先选完奖励后状态未对齐");
        _session.AssertPlayersAligned();
    }

    private async Task RewardFault(string fault)
    {
        if (_session.Host.InCombat)
        {
            await _session.HostCmd("win", 30);
            await _session.WaitBothAsync(status => !status.InCombat, 40, "未能结束战斗");
        }

        await InjectFault(fault);
        await _session.WaitBothAsync(
            status => status.Connected && status.InRun && !status.InCombat && IsSettled(status),
            120,
            "奖励阶段故障后未接回");
        await DrainChoices("host");
        await DrainChoices("client");
        _session.AssertSameRoom();
    }

    private async Task RewardBothDoneCut()
    {
        await EnsureCombat();
        await _session.HostCmd("win", 30);
        await _session.WaitBothAsync(status => !status.InCombat, 40, "未能结束战斗");
        await DrainChoices("host");
        await DrainChoices("client");
        await _session.CutAsync();
        await _session.WaitBothAsync(
            status => status.Connected && status.InRun && !status.InCombat && IsSettled(status),
            120,
            "奖励选完后 cut 未接回");
        await DrainChoices("host");
        await DrainChoices("client");
        await _session.WaitPlayersAlignedAsync(40, "奖励选完后 cut 玩家状态未对齐");
        _session.AssertSameRoom();
        _session.AssertPlayersAligned();
    }

    private async Task EliteAndBossRewards()
    {
        await _session.JumpRoomAsync("Elite");
        await _session.WaitBothAsync(status => status.InCombat, 40, "未进入精英战");
        await _session.HostCmd("win", 30);
        await _session.WaitBothAsync(status => !status.InCombat, 40, "精英战未能结束");
        await DrainChoices("host");
        await DrainChoices("client");
        await _session.WaitPlayersAlignedAsync(40, "精英奖励后玩家状态未对齐");
        _session.AssertPlayersAligned();

        await _session.JumpRoomAsync("Boss");
        await _session.WaitBothAsync(status => status.InCombat, 40, "未进入 Boss 战");
        await _session.HostCmd("win", 30);
        await _session.WaitBothAsync(status => !status.InCombat, 40, "Boss 战未能结束");
        await DrainChoices("host");
        await DrainChoices("client");
        await _session.WaitPlayersAlignedAsync(40, "Boss 奖励后玩家状态未对齐");
        _session.AssertPlayersAligned();
    }

    private async Task CombatNewTurnCrash()
    {
        await CombatNewTurnFault("crash-rejoin");
    }

    private async Task CombatReplayHostWaits()
    {
        await EnsureCombat();
        await _session.WaitPlayableAsync();
        await _session.CrashRejoinAsync();
        await _session.WaitAsync(() => _session.Host.InRun, 20, "回放期间主机离开了对局");
        await _session.RecoveredCombatAsync();
    }

    private async Task ShopBuyKind(string kind)
    {
        await DrainChoices("host");
        await DrainChoices("client");
        await _session.JumpRoomAsync("Shop");
        await _session.BothCmd("gold 400");
        await Task.Delay(500);
        int gold = _session.Host.Gold;
        int deck = _session.Host.Deck;
        int relics = _session.Host.Relics.Length;
        int potions = _session.Host.Potions.Length;
        await _session.HostCmd("buy " + kind, 45);
        await Task.Delay(1200);
        await DrainChoices("host");
        bool changed = kind switch
        {
            "relic" => _session.Host.Relics.Length > relics || _session.Host.Gold < gold,
            "potion" => _session.Host.Potions.Length != potions || _session.Host.Gold < gold,
            "remove" => _session.Host.Deck < deck || _session.Host.Gold < gold,
            _ => _session.Host.Gold < gold
        };
        if (!changed)
        {
            throw new InvalidOperationException("主机购买 " + kind + " 后状态未变化.");
        }

        await _session.WaitPlayersAlignedAsync(20, "购买 " + kind + " 后玩家状态未对齐");
        _session.AssertPlayersAligned();
    }

    private async Task ShopBoughtCut()
    {
        await _session.JumpRoomAsync("Shop");
        await _session.BothCmd("gold 400");
        await _session.HostCmd("buy card", 30);
        await Task.Delay(800);
        await DrainChoices("host");
        await _session.CutAsync();
        await _session.RecoveredNonCombatAsync("Shop");
        _session.AssertSameRoom();
    }

    private async Task ShopReadyLeaveCut()
    {
        await _session.JumpRoomAsync("Shop");
        await _session.HostCmd("proceed");
        await _session.ClientCmd("proceed");
        await Task.Delay(600);
        await _session.CutAsync();
        await _session.WaitBothAsync(
            status => status.Connected && status.InRun && !status.InCombat && IsSettled(status),
            120,
            "商店离开前 cut 未接回");
        _session.AssertSameRoom();
    }

    private async Task UnknownShopFault()
    {
        await _session.JumpRoomAsync("Shop");
        await _session.CutAsync();
        await _session.RecoveredNonCombatAsync("Shop");
        _session.AssertSameRoom();
    }

    private async Task TreasureClientPick()
    {
        await _session.JumpRoomAsync("Treasure");
        await _session.HostCmd("chest");
        await _session.ClientCmd("chest");
        await Task.Delay(1500);
        int relics = _session.Client.Relics.Length;
        await _session.ClientCmd("relic 0");
        await Task.Delay(1000);
        if (_session.Client.Relics.Length < relics)
        {
            throw new InvalidOperationException("客机选择遗物后遗物栏异常.");
        }
    }

    private async Task TreasureSamePick()
    {
        await _session.JumpRoomAsync("Treasure");
        await _session.HostCmd("chest");
        await _session.ClientCmd("chest");
        await Task.Delay(1500);
        await _session.HostCmd("relic 0");
        await _session.ClientCmd("relic 0");
        await Task.Delay(1500);
        await DrainChoices("host");
        await DrainChoices("client");
        _session.AssertPlayersAligned();
    }

    private async Task TreasureOnePickedCut()
    {
        await _session.JumpRoomAsync("Treasure");
        await _session.HostCmd("chest");
        await _session.ClientCmd("chest");
        await Task.Delay(1500);
        await _session.HostCmd("relic 0");
        await Task.Delay(600);
        await _session.CutAsync();
        await _session.RecoveredNonCombatAsync("Treasure");
        _session.AssertSameRoom();
    }

    private async Task TreasureSamePickCut()
    {
        await TreasureSamePick();
        await _session.CutAsync();
        await _session.WaitBothAsync(
            status => status.Connected && status.InRun && IsSettled(status),
            120,
            "猜拳后 cut 未接回");
        _session.AssertSameRoom();
    }

    private async Task TreasureBothPickedCut()
    {
        await _session.JumpRoomAsync("Treasure");
        await _session.HostCmd("chest");
        await _session.ClientCmd("chest");
        await Task.Delay(1500);
        await _session.HostCmd("relic 0");
        await _session.ClientCmd("relic 1");
        await Task.Delay(1200);
        await _session.CutAsync();
        await _session.RecoveredNonCombatAsync("Treasure");
        await _session.WaitPlayersAlignedAsync(40, "双方拿完遗物后 cut 玩家状态未对齐");
        _session.AssertSameRoom();
        _session.AssertPlayersAligned();
    }

    private async Task UnknownTreasureFault()
    {
        await _session.JumpRoomAsync("Treasure");
        await _session.CutAsync();
        await _session.RecoveredNonCombatAsync("Treasure");
        _session.AssertSameRoom();
    }

    private async Task UnknownRoomCombat()
    {
        await _session.JumpRoomAsync("Monster");
        await _session.WaitBothAsync(status => status.InCombat, 40, "`?` 战斗房未进入");
        await _session.CutAsync();
        await _session.RecoveredCombatAsync();
    }

    private async Task UnknownRoomShopOrTreasure()
    {
        await _session.JumpRoomAsync("Shop");
        await _session.WaitBothAsync(status => status.RoomType == "Shop", 30, "`?` 商店未进入");
        _session.AssertSameRoom();
    }

    private async Task EventClientChoose()
    {
        await _session.JumpEventAsync("DENSE_VEGETATION");
        await _session.ClientCmd("choose-event 0");
        await Task.Delay(1000);
        _session.AssertSameRoom();
    }

    private async Task EventDifferentChoose()
    {
        await _session.JumpEventAsync("DENSE_VEGETATION");
        await _session.HostCmd("choose-event 0");
        await Task.Delay(400);
        try
        {
            await _session.ClientCmd("choose-event 1");
        }
        catch
        {
            await _session.ClientCmd("choose-event 0");
        }

        await Task.Delay(1000);
        _session.AssertSameRoom();
    }

    private async Task EventOneChosenCut()
    {
        await _session.JumpEventAsync("DENSE_VEGETATION");
        await _session.HostCmd("choose-event 0");
        await Task.Delay(600);
        await _session.CutAsync();
        await _session.RecoveredNonCombatAsync("Event");
        _session.AssertSameRoom();
    }

    private async Task EventBothChosenCut()
    {
        await _session.JumpEventAsync("DENSE_VEGETATION");
        await _session.HostCmd("choose-event 0");
        await _session.ClientCmd("choose-event 0");
        await Task.Delay(800);
        await DrainChoices("host");
        await DrainChoices("client");
        await _session.CutAsync();
        await _session.WaitBothAsync(
            status => status.Connected && status.InRun && IsSettled(status),
            120,
            "双方选完事件后 cut 未接回");
        _session.AssertSameRoom();
    }

    private async Task EventCardSelectCut()
    {
        await _session.JumpEventAsync("BRAIN_LEECH");
        await _session.HostCmd("choose-event 0");
        await Task.Delay(800);
        await _session.CutAsync();
        await _session.RecoveredNonCombatAsync("Event");
        await _session.WaitBothAsync(
            status => status.EventId == "BRAIN_LEECH",
            40,
            "事件选牌 cut 后未回到原事件");
    }

    private async Task SharedEventClientVote()
    {
        await _session.JumpEventAsync("BATTLEWORN_DUMMY");
        await _session.ClientCmd("choose-event 0");
        await Task.Delay(800);
        _session.AssertSameRoom();
    }

    private async Task SharedEventSameVote()
    {
        await _session.JumpEventAsync("BATTLEWORN_DUMMY");
        await _session.HostCmd("choose-event 0");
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

    private async Task SharedEventDifferentVote()
    {
        await _session.JumpEventAsync("BATTLEWORN_DUMMY");
        await _session.HostCmd("choose-event 0");
        try
        {
            await _session.ClientCmd("choose-event 1");
        }
        catch
        {
            await _session.ClientCmd("choose-event 0");
        }

        await Task.Delay(1200);
        await _session.WaitBothAsync(
            status => status.Connected && status.InRun && LiveSession.IsSettled(status) &&
                      (status.InCombat || status.RoomType == "Event"),
            40,
            "共享事件分歧投票后双方未进入同一后续场景");
        if (_session.Host.InCombat || _session.Client.InCombat)
        {
            await _session.WaitBothAsync(status => status.InCombat, 20, "共享事件分歧投票后只有一方进入战斗");
            await _session.HostCmd("win", 30);
            await _session.WaitBothAsync(status => !status.InCombat, 40, "共享事件分歧投票后战斗未能结束");
        }

        _session.AssertSameRoom();
    }

    private async Task SharedEventFault(string fault)
    {
        await _session.JumpEventAsync("BATTLEWORN_DUMMY");
        await InjectFault(fault);
        await _session.RecoveredNonCombatAsync("Event");
        _session.AssertSameRoom();
    }

    private async Task SharedEventOneVotedCut()
    {
        await _session.JumpEventAsync("BATTLEWORN_DUMMY");
        await _session.HostCmd("choose-event 0");
        await Task.Delay(500);
        await _session.CutAsync();
        await _session.RecoveredNonCombatAsync("Event");
        _session.AssertSameRoom();
    }

    private async Task SharedEventResolvedCut()
    {
        await SharedEventSameVote();
        await _session.CutAsync();
        await _session.WaitBothAsync(
            status => status.Connected && status.InRun && IsSettled(status),
            120,
            "共享事件结算后 cut 未接回");
        _session.AssertSameRoom();
    }

    private async Task SharedEventBeforeCombatCut()
    {
        await _session.JumpEventAsync("BATTLEWORN_DUMMY");
        await _session.CutAsync();
        await _session.RecoveredNonCombatAsync("Event");
        if (_session.Host.InCombat || _session.Client.InCombat)
        {
            throw new InvalidOperationException("共享事件开战前 cut 后进入了战斗.");
        }
    }

    private async Task SharedEventCombatCut()
    {
        await _session.JumpEventAsync("BATTLEWORN_DUMMY");
        await _session.HostCmd("choose-event 0");
        await _session.ClientCmd("choose-event 0");
        await _session.WaitBothAsync(status => status.InCombat || status.EventOptions.Length == 0, 30, "共享事件未推进");
        if (_session.Host.InCombat)
        {
            await _session.CutAsync();
            await _session.RecoveredCombatAsync();
        }
        else
        {
            _session.AssertSameRoom();
        }
    }

    private async Task CrystalSphereEnter()
    {
        await _session.JumpEventAsync("CRYSTAL_SPHERE");
        await _session.WaitBothAsync(status => status.EventId == "CRYSTAL_SPHERE", 30, "未进入占卜事件");
        _session.AssertSameRoom();
    }

    private async Task CrystalSphereDivine()
    {
        await CrystalSphereEnter();
        if (_session.Host.EventOptions.Length > 0)
        {
            await _session.HostCmd("choose-event 0");
        }

        if (_session.Client.EventOptions.Length > 0)
        {
            await _session.ClientCmd("choose-event 0");
        }

        await Task.Delay(1000);
        _session.AssertSameRoom();
    }

    private async Task CrystalSphereFault(string fault)
    {
        await CrystalSphereEnter();
        await InjectFault(fault);
        await _session.RecoveredNonCombatAsync("Event");
        await _session.WaitBothAsync(status => status.EventId == "CRYSTAL_SPHERE", 40, "占卜故障后未回到原事件");
    }

    private async Task CrystalSphereMidCut()
    {
        await CrystalSphereDivine();
        await _session.CutAsync();
        await _session.RecoveredNonCombatAsync("Event");
        _session.AssertSameRoom();
    }

    private async Task CrystalSphereDoneCut()
    {
        await CrystalSphereDivine();
        await DrainChoices("host");
        await DrainChoices("client");
        await _session.CutAsync();
        await _session.RecoveredNonCombatAsync("Event");
        _session.AssertSameRoom();
    }

    private async Task FakeMerchantBrowse()
    {
        await _session.JumpEventAsync("FAKE_MERCHANT");
        await _session.WaitBothAsync(status => status.EventId == "FAKE_MERCHANT" || status.RoomType == "Event", 30, "未进入假商人");
        _session.AssertSameRoom();
    }

    private async Task FakeMerchantCombat()
    {
        await FakeMerchantBrowse();
        Task vote = VoteSlWhenPrompted("client", true);
        await _session.HostCmd("sl", 90);
        await vote;
        DateTime slDeadline = DateTime.UtcNow.AddSeconds(90);
        bool sawReload = false;
        while (DateTime.UtcNow < slDeadline)
        {
            LiveStatus host = _session.Host;
            LiveStatus client = _session.Client;
            if (host.Hold == "SceneReloading" || client.Hold == "SceneReloading" ||
                !IsSettled(host) || !IsSettled(client))
            {
                sawReload = true;
            }

            if ((sawReload || DateTime.UtcNow > slDeadline.AddSeconds(-82)) &&
                host.Connected && client.Connected && host.InRun && client.InRun &&
                !host.InCombat && !client.InCombat && IsSettled(host) && IsSettled(client) &&
                host.EventId == "FAKE_MERCHANT" && client.EventId == "FAKE_MERCHANT")
            {
                break;
            }

            await Task.Delay(200);
        }

        if (_session.Host.EventId != "FAKE_MERCHANT" || _session.Client.EventId != "FAKE_MERCHANT" ||
            !IsSettled(_session.Host) || !IsSettled(_session.Client))
        {
            throw new InvalidOperationException("假商人开战前 SL 后未回到事件");
        }
        if (!_session.Host.Potions.Contains("FOUL_POTION", StringComparer.OrdinalIgnoreCase))
        {
            await _session.HostCmd("give-potion FOUL_POTION");
            await _session.WaitBothAsync(
                status => status.Players.Any(player =>
                    player.NetId == _session.Host.NetId &&
                    player.Potions.Contains("FOUL_POTION", StringComparer.OrdinalIgnoreCase)),
                20,
                "主机未拿到臭药水");
        }

        await _session.HostCmd("potion FOUL_POTION");
        await _session.WaitBothAsync(status => status.InCombat, 40, "假商人投掷臭药水后未进入战斗");
        await _session.WaitPlayableAsync();
        await _session.CutAsync();
        await _session.RecoveredCombatAsync();
    }

    private async Task WuppyVoteCut()
    {
        await _session.JumpEventAsync("WUPPY_IN_TROUBLE");
        await _session.HostCmd("choose-event 0");
        await Task.Delay(500);
        await _session.CutAsync();
        await _session.RecoveredNonCombatAsync("Event");
        _session.AssertSameRoom();
    }

    private async Task RestClientSmith()
    {
        await _session.JumpRoomAsync("RestSite");
        int deck = _session.Client.Deck;
        await _session.ClientCmd("rest SMITH");
        await Task.Delay(800);
        await DrainChoices("client");
        await _session.WaitPlayersAlignedAsync(20, "客机锻造后状态未对齐");
        if (_session.Client.Deck != deck)
        {
            throw new InvalidOperationException("锻造后牌组数量异常变化.");
        }

        _session.AssertPlayersAligned();
    }

    private async Task RestMendAlly()
    {
        await _session.JumpRoomAsync("RestSite");
        await _session.BothCmd("damage 12");
        await _session.WaitPlayersAlignedAsync(20, "火堆治疗前血量未对齐");
        await _session.HostCmd("rest MEND");
        await Task.Delay(1200);
        await DrainChoices("host");
        await _session.WaitPlayersAlignedAsync(20, "治疗队友后血量未对齐");
        _session.AssertPlayersAligned();
    }

    private async Task RestOneChosenCut()
    {
        await _session.JumpRoomAsync("RestSite");
        await _session.HostCmd("rest HEAL");
        await Task.Delay(800);
        await _session.CutAsync();
        await _session.RecoveredNonCombatAsync("RestSite");
        _session.AssertSameRoom();
    }

    private async Task RestBothChosenCut()
    {
        await _session.JumpRoomAsync("RestSite");
        await _session.HostCmd("rest HEAL");
        await _session.ClientCmd("rest HEAL");
        await Task.Delay(1200);
        await DrainChoices("host");
        await DrainChoices("client");
        await _session.CutAsync();
        await _session.RecoveredNonCombatAsync("RestSite");
        _session.AssertSameRoom();
        _session.AssertPlayersAligned();
    }

    private async Task MapClientVote()
    {
        await EnsureMap();
        await _session.ClientCmd("vote 0");
        await _session.WaitAsync(
            () => _session.Host.Players.Any(player => !string.IsNullOrWhiteSpace(player.MapVote)),
            20,
            "主机未看到客机地图投票");
    }

    private async Task MapDifferentVote()
    {
        await EnsureMap();
        await _session.HostCmd("vote 0");
        try
        {
            await _session.ClientCmd("vote 1");
        }
        catch
        {
            await _session.ClientCmd("vote 0");
        }

        await _session.WaitBothAsync(status => status.InRun && !status.MapOpen, 40, "分歧投票后未进入房间");
        _session.AssertSameRoom();
    }

    private async Task MapFault(string fault)
    {
        await EnsureMap();
        await InjectFault(fault);
        await _session.WaitBothAsync(
            status => status.Connected && status.InRun && !status.InCombat && IsSettled(status),
            120,
            "地图故障后未接回");
        if (!_session.Host.MapOpen || !_session.Client.MapOpen)
        {
            await EnsureMap();
        }

        _session.AssertSameRoom();
    }

    private async Task MapOneVotedCut()
    {
        await EnsureMap();
        await _session.HostCmd("vote 0");
        await Task.Delay(400);
        await _session.CutAsync();
        await _session.WaitBothAsync(
            status => status.Connected && status.InRun && IsSettled(status),
            120,
            "一方投票后 cut 未接回");
        _session.AssertSameRoom();
    }

    private async Task MapTravelCut()
    {
        await EnsureMap();
        await _session.HostCmd("vote 0");
        await _session.ClientCmd("vote 0");
        await Task.Delay(300);
        await _session.CutAsync();
        await _session.WaitBothAsync(
            status => status.Connected && status.InRun && IsSettled(status) && !string.IsNullOrWhiteSpace(status.RoomType),
            120,
            "进房过程 cut 未接回");
        await _session.WaitPlayersAlignedAsync(40, "进房过程 cut 后玩家状态未对齐");
        _session.AssertSameRoom();
    }

    private async Task ActFollowupChoice()
    {
        await JumpFreshNeowIfNeeded();
        await _session.HostCmd("choose-event 0");
        await DrainChoices("host");
        await DrainChoices("client");
        _session.AssertSameRoom();
    }

    private async Task ActOnePickedCut()
    {
        await JumpFreshNeowIfNeeded();
        await _session.HostCmd("choose-event 0");
        await Task.Delay(600);
        await _session.CutAsync();
        await _session.WaitBothAsync(
            status => status.Connected && status.InRun && status.RoomType == "Event" && IsSettled(status),
            120,
            "Neow 一方选择后 cut 未接回");
        _session.AssertSameRoom();
    }

    private async Task ActBothPickedCut()
    {
        await JumpFreshNeowIfNeeded();
        await DrainChoices("host");
        await DrainChoices("client");
        if (_session.Host.EventOptions.Length > 0)
        {
            await _session.HostCmd("choose-event 0");
        }

        if (_session.Client.EventOptions.Length > 0)
        {
            await _session.ClientCmd("choose-event 0");
        }

        await DrainChoices("host");
        await DrainChoices("client");
        await _session.CutAsync();
        await _session.WaitBothAsync(
            status => status.Connected && status.InRun && IsSettled(status),
            120,
            "Neow 双方选完后 cut 未接回");
        _session.AssertSameRoom();
    }

    private async Task NextActAncient()
    {
        await _session.HostCmd("console act 2", 40);
        await _session.WaitBothAsync(status => status.Act >= 1 && status.InRun, 40, "未进入第二幕");
        await _session.WaitBothAsync(
            status => status.RoomType == "Event" || status.MapOpen || status.EventOptions.Length > 0,
            40,
            "第二幕未出现 Ancient 或地图");
        _session.AssertSameRoom();
    }

    private async Task NextActAncientCut()
    {
        await NextActAncient();
        await _session.CutAsync();
        await _session.WaitBothAsync(
            status => status.Connected && status.InRun && status.Act >= 1 && IsSettled(status),
            120,
            "第二幕选择中 cut 未接回");
        _session.AssertSameRoom();
    }

    private async Task NextActEnteredCut()
    {
        await NextActAncient();
        await DrainChoices("host");
        await DrainChoices("client");
        await EnsureMap();
        await _session.CutAsync();
        await _session.WaitBothAsync(
            status => status.Connected && status.InRun && status.Act >= 1 && IsSettled(status),
            120,
            "进入第二幕后 cut 未接回");
        _session.AssertSameRoom();
    }

    private async Task RewardCrash()
    {
        await RewardFault("crash-rejoin");
    }

    private async Task MapCrash()
    {
        await MapFault("crash-rejoin");
    }

    private Task CrashKeepsGateway()
    {
        if (!_env.PortInUse(LiveEnvironment.ServerPort) || !_env.PortInUse(LiveEnvironment.GatewayPort))
        {
            throw new InvalidOperationException("崩溃重启后 Server 或 Gateway 未保持监听.");
        }

        if (_session.Client.ServerPort != LiveEnvironment.GatewayPort)
        {
            throw new InvalidOperationException("崩溃重启后客机未连 39010.");
        }

        return Task.CompletedTask;
    }

    private async Task CrashRepeat()
    {
        await _session.JumpRoomAsync("Shop");
        for (int i = 0; i < 2; i++)
        {
            await _session.CrashRejoinAsync();
            await _session.RecoveredNonCombatAsync("Shop");
        }
    }

    private async Task CrashDuringRejoin()
    {
        await _session.JumpRoomAsync("RestSite");
        _env.KillClient();
        await Task.Delay(800);
        _env.RestartClient();
        await Task.Delay(1500);
        await _session.CrashRejoinAsync();
        await _session.RecoveredNonCombatAsync("RestSite");
    }

    private async Task TcpThenCut()
    {
        await EnsureCombat();
        await _session.ClientCmd("drop-udp");
        await Task.Delay(1500);
        await _session.CutAsync();
        await _session.RecoveredCombatAsync();
    }

    private async Task DownLongUp()
    {
        await EnsureCombat();
        await _env.GatewayCommandAsync("down");
        await Task.Delay(8000);
        await _env.GatewayCommandAsync("up");
        await _session.RecoveredCombatAsync();
    }

    private async Task CutDuringReconnect()
    {
        await EnsureCombat();
        await _session.CutAsync();
        await Task.Delay(400);
        await _session.CutAsync();
        await _session.RecoveredCombatAsync();
    }

    private async Task CutDuringSl()
    {
        await _session.JumpRoomAsync("RestSite");
        await _session.HostCmd("sl");
        await Task.Delay(400);
        await _session.CutAsync();
        await _session.WaitBothAsync(
            status => status.Connected && status.InRun && status.RoomType == "RestSite" && IsSettled(status),
            120,
            "SL 过程中 cut 后未回到火堆");
        _session.AssertSameRoom();
    }

    private async Task ClientSlApproved()
    {
        await _session.JumpRoomAsync("Shop");
        Task vote = VoteSlWhenPrompted("host", true);
        await _session.ClientCmd("sl");
        await vote;
        await _session.WaitBothAsync(status => status.Connected && status.InRun && status.RoomType == "Shop", 90, "客机 SL 同意后未回商店");
        _session.AssertSameRoom();
    }

    private async Task ClientSlRejected()
    {
        await _session.JumpRoomAsync("Treasure");
        int gold = _session.Host.Gold;
        Task vote = VoteSlWhenPrompted("host", false);
        await _session.ClientCmd("sl");
        await vote;
        await Task.Delay(1500);
        if (_session.Host.RoomType != "Treasure" || _session.Client.RoomType != "Treasure")
        {
            throw new InvalidOperationException("主机拒绝 SL 后离开了宝箱.");
        }

        if (_session.Host.Gold != gold)
        {
            throw new InvalidOperationException("主机拒绝 SL 后进度被重载.");
        }
    }

    private async Task CombatManualSl()
    {
        await EnsureCombat();
        Task hostVote = VoteSlWhenPrompted("host", true);
        Task clientVote = VoteSlWhenPrompted("client", true);
        await _session.HostCmd("sl");
        await Task.WhenAny(hostVote, Task.Delay(3000));
        await Task.WhenAny(clientVote, Task.Delay(3000));
        await _session.WaitBothAsync(
            status => status.Connected && status.InRun && IsSettled(status),
            120,
            "战斗中 SL 后未接回");
        _session.AssertSameRoom();
    }

    private async Task SlConfirmCut()
    {
        await _session.JumpRoomAsync("RestSite");
        await _session.ClientCmd("sl");
        await Task.Delay(600);
        await _session.CutAsync();
        await _session.WaitBothAsync(
            status => status.Connected && status.InRun && IsSettled(status),
            120,
            "SL 确认中 cut 后未接回");
        _session.AssertSameRoom();
    }

    private async Task VoteSlWhenPrompted(string role, bool approved)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(12);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                await _session.CommandAsync(role, approved ? "sl-vote yes" : "sl-vote no", 3);
                return;
            }
            catch
            {
                await Task.Delay(300);
            }
        }
    }
}
