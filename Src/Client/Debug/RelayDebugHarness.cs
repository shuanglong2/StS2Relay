using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.DevConsole;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Events.Custom;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.RestSite;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.FeedbackScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using StS2Relay.Common;

namespace StS2Relay.Client;

internal static class RelayDebugHarness
{
    private static RelayDebugPump? _pump;

    public static bool Enabled { get; private set; }
    public static string Role { get; private set; } = string.Empty;
    public static string Drive { get; private set; } = "auto";

    public static void Ensure()
    {
        ParseArgs();
        if (!Enabled)
        {
            return;
        }

        TryAttach();
    }

    [HarmonyPatch(typeof(NMainMenu), "_Ready")]
    private static class MainMenuReadyPatch
    {
        private static void Postfix()
        {
            if (Enabled)
            {
                TryAttach();
            }
        }
    }

    [HarmonyPatch(typeof(NSendFeedbackScreen), nameof(NSendFeedbackScreen.Open))]
    private static class FeedbackOpenPatch
    {
        private static bool Prefix(NSendFeedbackScreen __instance)
        {
            if (!Enabled)
            {
                return true;
            }

            if (__instance.Visible)
            {
                __instance.Close();
            }

            RelayLog.Warn("调试编排阻止了反馈界面打开.");
            return false;
        }
    }

    [HarmonyPatch(typeof(NFeedbackScreenOpener), nameof(NFeedbackScreenOpener.OpenFeedbackScreen))]
    private static class FeedbackOpenerPatch
    {
        private static bool Prefix(ref Task __result)
        {
            if (!Enabled)
            {
                return true;
            }

            __result = Task.CompletedTask;
            RelayLog.Warn("调试编排阻止了反馈界面打开.");
            return false;
        }
    }

    [HarmonyPatch(typeof(NGame), "_Ready")]
    private static class GameReadyPatch
    {
        private static void Postfix()
        {
            if (Enabled)
            {
                TryAttach();
            }
        }
    }

    private static void ParseArgs()
    {
        foreach (string raw in OS.GetCmdlineArgs())
        {
            string text = raw.TrimStart('-');
            int split = text.IndexOf('=');
            string key = split > 0 ? text[..split] : text;
            string value = split > 0 ? text[(split + 1)..] : string.Empty;
            switch (key)
            {
                case "relay-debug":
                    Enabled = true;
                    break;
                case "relay-role":
                    Role = value.Trim().ToLowerInvariant();
                    Enabled = true;
                    break;
                case "relay-drive":
                    Drive = string.IsNullOrWhiteSpace(value) ? "auto" : value.Trim().ToLowerInvariant();
                    Enabled = true;
                    break;
                case "relay-status":
                    StatusPath = value;
                    break;
                case "relay-cmd":
                    CommandPath = value;
                    break;
            }
        }
    }

    internal static string StatusPath { get; private set; } = string.Empty;
    internal static string CommandPath { get; private set; } = string.Empty;
    internal static bool ManualDrive => Drive == "manual";

    private static void TryAttach()
    {
        try
        {
            NGame? game = NGame.Instance;
            if (game == null || !GodotObject.IsInstanceValid(game))
            {
                return;
            }

            if (_pump != null && GodotObject.IsInstanceValid(_pump))
            {
                return;
            }

            _pump = new RelayDebugPump
            {
                Name = "Sts2RelayDebugPump",
                ProcessMode = Node.ProcessModeEnum.Always
            };
            game.AddChild(_pump);
            RelayLog.Info($"调试编排已启动, 角色 {Role}, 驾驶 {Drive}.");
        }
        catch (Exception error)
        {
            RelayLog.Warn($"调试编排启动失败: {error.Message}");
        }
    }
}

internal partial class RelayDebugPump : Node
{
    private double _elapsed;
    private double _nextTick;
    private bool _hostStarted;
    private bool _joinStarted;
    private bool _readySent;
    private string _lastCommand = string.Empty;
    private string _phase = "boot";
    private string _lastCmdSeq = string.Empty;
    private bool _lastCmdOk = true;
    private string _lastCmdError = string.Empty;
    private bool _cmdBusy;
    private readonly HashSet<ulong> _clickedCards = new();
    private ulong _cardScreenId;
    private MapCoord? _votedFrom;
    private MapCoord? _combatCoord;
    private DevConsole? _console;

    public override void _Process(double delta)
    {
        _elapsed += delta;
        if (_elapsed < _nextTick)
        {
            return;
        }

        _nextTick = _elapsed + 0.35;
        try
        {
            DismissModals();
            Drive();
            HandleCommand();
            WriteStatus();
        }
        catch (Exception error)
        {
            RelayLog.Warn($"调试编排循环失败: {error.Message}");
        }
    }

    private void Drive()
    {
        TryClickAncientDialogue();
        if (RunManager.Instance?.IsInProgress == true && !ReloadGuards.IsReloading)
        {
            ReconnectRunner.SaveTicket();
        }

        if (CombatManager.Instance.IsInProgress)
        {
            _phase = "combat";
            _combatCoord = RunManager.Instance?.State?.CurrentMapCoord;
            if (!ReloadGuards.IsReloading &&
                CurrentService() is not NetClientGameService { IsConnected: false })
            {
                TryCardSelect();
            }

            return;
        }

        NCharacterSelectScreen? select = FindSelect();
        if (select != null && GodotObject.IsInstanceValid(select) && select.Visible)
        {
            _phase = "character_select";
            TryEmbark(select);
            return;
        }

        if (NRun.Instance != null)
        {
            _phase = DetectRunPhase();
            if (ReloadGuards.IsReloading ||
                CurrentService() is NetClientGameService { IsConnected: false })
            {
                return;
            }

            if (TryCardSelect())
            {
                return;
            }

            if (RelayDebugHarness.ManualDrive)
            {
                return;
            }

            TryEvent();
            TryProceed();
            TryMapVote();
            return;
        }

        if (RelayDebugHarness.Role == "client")
        {
            _phase = "join";
            TryJoinRoom();
        }
        else if (RelayDebugHarness.Role == "host")
        {
            _phase = "hosting";
            TryHostRoom();
        }
    }

    private string DetectRunPhase()
    {
        AbstractRoom? room = RunManager.Instance.State?.CurrentRoom;
        if (room == null)
        {
            return NMapScreen.Instance?.IsOpen == true ? "map" : "run";
        }

        return room.RoomType switch
        {
            RoomType.Shop => "shop",
            RoomType.Treasure => "treasure",
            RoomType.RestSite => "rest",
            RoomType.Event => "event",
            RoomType.Monster or RoomType.Elite or RoomType.Boss => "combat_room",
            RoomType.Map => "map",
            _ => "run"
        };
    }

    private void TryHostRoom()
    {
        if (_hostStarted)
        {
            return;
        }

        NMainMenu? menu = NGame.Instance?.MainMenu;
        if (menu == null || !GodotObject.IsInstanceValid(menu))
        {
            return;
        }

        NCharacterSelectScreen? existing = FindSelect();
        if (existing != null && existing.Visible)
        {
            _hostStarted = true;
            return;
        }

        try
        {
            _hostStarted = true;
            menu.OpenMultiplayerSubmenu().FastHost(GameMode.Standard, isCustom: false);
            RelayLog.Info("调试: 主机已自动开房.");
        }
        catch (Exception error)
        {
            _hostStarted = false;
            RelayLog.Warn($"调试: 自动开房失败: {error.Message}");
        }
    }

    private void TryJoinRoom()
    {
        if (_joinStarted || RunManager.Instance?.IsInProgress == true || CurrentService()?.IsConnected == true)
        {
            return;
        }

        if (RelayDebugHarness.Role != "host" && ReconnectRunner.TryAutoRejoinFromMenu())
        {
            return;
        }

        NJoinFriendScreen? screen = FindJoinScreen();
        if (screen == null)
        {
            NMainMenu? menu = NGame.Instance?.MainMenu;
            if (menu != null && GodotObject.IsInstanceValid(menu))
            {
                try
                {
                    menu.OpenMultiplayerSubmenu().OnJoinFriendsPressed();
                }
                catch
                {
                }
            }

            return;
        }

        _joinStarted = true;
        _ = JoinFirstRoomAsync(screen);
    }

    private async Task JoinFirstRoomAsync(NJoinFriendScreen screen)
    {
        try
        {
            for (int attempt = 0; attempt < 40; attempt++)
            {
                IReadOnlyList<RelayRoomInfo> rooms = await RelayApi.ListRoomsAsync(
                    RelayConfig.ServerHost,
                    RelayConfig.ServerPort,
                    CancellationToken.None);
                RelayRoomInfo? room = rooms.FirstOrDefault(item => item.Joinable) ?? rooms.FirstOrDefault();
                if (room != null)
                {
                    ulong netId = RelayConfig.GetOrCreateClientNetId();
                    RelayNameDirectory.Register(netId, RelayConfig.EffectiveNickname);
                    RelayClientInitializer initializer = new(room, netId, RelayConfig.EffectiveNickname);
                    RelayLog.Info($"调试: 加入房间 {room.RoomId}");
                    await screen.JoinGameAsync(initializer);
                    for (int wait = 0; wait < 40 && FindSelect() == null && RunManager.Instance?.IsInProgress != true; wait++)
                    {
                        await Task.Delay(250);
                    }

                    if (FindSelect() == null && RunManager.Instance?.IsInProgress != true)
                    {
                        RelayLog.Warn("调试: 加入后仍未进入角色选择, 准备重试.");
                        _joinStarted = false;
                    }

                    return;
                }

                await Task.Delay(500);
            }

            RelayLog.Warn("调试: 等待房间超时.");
            _joinStarted = false;
        }
        catch (Exception error)
        {
            RelayLog.Warn($"调试: 加入房间失败: {error.Message}");
            _joinStarted = false;
        }
    }

    private void TryEmbark(NCharacterSelectScreen screen)
    {
        if (screen.Lobby == null || screen.Lobby.Players.Count < 2)
        {
            return;
        }

        NConfirmButton? embark = screen.GetNodeOrNull<NConfirmButton>("ConfirmButton");
        if (embark == null || _readySent)
        {
            return;
        }

        _readySent = true;
        embark.ForceClick();
        RelayLog.Info("调试: 角色选择已准备.");
        ReconnectRunner.SaveTicket();
    }

    private static bool HasBlockingOverlay() => (NOverlayStack.Instance?.ScreenCount ?? 0) > 0;

    private static void RevealCoveredOverlays()
    {
        if (!HasBlockingOverlay() || NMapScreen.Instance?.IsOpen != true)
        {
            return;
        }

        if (NOverlayStack.Instance?.Peek() is NRewardsScreen { IsComplete: true })
        {
            return;
        }

        NMapScreen.Instance.Close(animateOut: false);
        RelayLog.Warn("地图打开时仍有奖励或选牌遮罩, 先关闭地图以便继续处理.");
    }

    private bool TryCardSelect()
    {
        Node? root = NGame.Instance;
        if (root == null)
        {
            return false;
        }

        RevealCoveredOverlays();

        if (TryHandSelect())
        {
            return true;
        }

        if (TryCrystalSphere())
        {
            return true;
        }

        foreach (NCardRewardSelectionScreen rewardCards in FindAll<NCardRewardSelectionScreen>(root))
        {
            if (!GodotObject.IsInstanceValid(rewardCards) ||
                !rewardCards.IsInsideTree() ||
                !rewardCards.Visible ||
                !rewardCards.IsVisibleInTree())
            {
                continue;
            }

            NCardHolder? rewardCard = FindAll<NCardHolder>(rewardCards)
                .FirstOrDefault(holder => GodotObject.IsInstanceValid(holder) && holder.Visible);
            rewardCard?.EmitSignal(NCardHolder.SignalName.Pressed, rewardCard);
            return true;
        }

        foreach (NRewardsScreen rewards in FindAll<NRewardsScreen>(root))
        {
            if (!GodotObject.IsInstanceValid(rewards) || !rewards.IsInsideTree())
            {
                continue;
            }

            bool hasPotionSlots = false;
            try
            {
                RunState? state = RunManager.Instance?.State;
                hasPotionSlots = state != null && LocalContext.GetMe(state)?.HasOpenPotionSlots == true;
            }
            catch
            {
            }

            NRewardButton? reward = FindAll<NRewardButton>(rewards)
                .FirstOrDefault(button =>
                    button.Visible &&
                    button.IsEnabled &&
                    (button.Reward is not PotionReward || hasPotionSlots));
            if (reward != null)
            {
                reward.ForceClick();
                return true;
            }

            NProceedButton? proceed = FindAll<NProceedButton>(rewards)
                .FirstOrDefault(button => button.Visible && button.IsEnabled);
            if (proceed != null)
            {
                proceed.ForceClick();
                return true;
            }
        }

        foreach (NChooseABundleSelectionScreen bundles in FindAll<NChooseABundleSelectionScreen>(root))
        {
            if (!GodotObject.IsInstanceValid(bundles) || !bundles.Visible || !bundles.IsVisibleInTree())
            {
                continue;
            }

            NConfirmButton? bundleConfirm = FindAll<NConfirmButton>(bundles)
                .FirstOrDefault(button => button.Visible && button.IsEnabled);
            if (bundleConfirm != null)
            {
                bundleConfirm.ForceClick();
                return true;
            }

            NCardBundle? bundle = FindAll<NCardBundle>(bundles)
                .FirstOrDefault(item => GodotObject.IsInstanceValid(item) && item.Visible && item.IsVisibleInTree());
            bundle?.Hitbox.ForceClick();
            return true;
        }

        foreach (NChooseACardSelectionScreen choose in FindAll<NChooseACardSelectionScreen>(root))
        {
            if (!GodotObject.IsInstanceValid(choose) || !choose.Visible || !choose.IsVisibleInTree())
            {
                continue;
            }

            NCardHolder? card = FindAll<NCardHolder>(choose)
                .FirstOrDefault(holder => GodotObject.IsInstanceValid(holder) && holder.Visible);
            card?.EmitSignal(NCardHolder.SignalName.Pressed, card);
            return true;
        }

        foreach (NChooseARelicSelection relics in FindAll<NChooseARelicSelection>(root))
        {
            if (!GodotObject.IsInstanceValid(relics) || !relics.Visible || !relics.IsVisibleInTree())
            {
                continue;
            }

            NClickableControl? relic = FindAll<NClickableControl>(relics)
                .FirstOrDefault(button => button.Visible && button.IsEnabled);
            relic?.ForceClick();
            return true;
        }

        foreach (NCardGridSelectionScreen screen in FindAll<NCardGridSelectionScreen>(root))
        {
            if (!GodotObject.IsInstanceValid(screen) || !screen.Visible || !screen.IsVisibleInTree())
            {
                continue;
            }

            ulong screenId = screen.GetInstanceId();
            if (_cardScreenId != screenId)
            {
                _cardScreenId = screenId;
                _clickedCards.Clear();
            }

            Control? preview = screen.GetNodeOrNull<Control>("%PreviewContainer")
                ?? screen.FindChild("*Preview*", recursive: true, owned: false) as Control;
            if (preview != null && preview.Visible)
            {
                NConfirmButton? previewConfirm = FindAll<NConfirmButton>(preview)
                    .FirstOrDefault(button => button.Visible && button.IsEnabled);
                previewConfirm?.ForceClick();
                return true;
            }

            NConfirmButton? confirm = FindAll<NConfirmButton>(screen)
                .FirstOrDefault(button => button.Visible && button.IsEnabled);
            if (confirm != null)
            {
                confirm.ForceClick();
                return true;
            }

            NGridCardHolder? card = FindAll<NGridCardHolder>(screen)
                .FirstOrDefault(holder =>
                    GodotObject.IsInstanceValid(holder) &&
                    holder.Visible &&
                    !_clickedCards.Contains(holder.GetInstanceId()));
            if (card != null)
            {
                _clickedCards.Add(card.GetInstanceId());
                card.EmitSignal(NCardHolder.SignalName.Pressed, card);
            }

            return true;
        }

        _cardScreenId = 0;
        _clickedCards.Clear();
        return false;
    }

    private static bool TryHandSelect()
    {
        NPlayerHand? hand = NCombatRoom.Instance?.Ui?.Hand;
        if (hand == null || !GodotObject.IsInstanceValid(hand) || !hand.IsInCardSelection)
        {
            return false;
        }

        NConfirmButton? confirm = FindAll<NConfirmButton>(hand)
            .FirstOrDefault(button => button.Visible && button.IsEnabled);
        if (confirm != null)
        {
            confirm.ForceClick();
            return true;
        }

        NHandCardHolder? holder = hand.ActiveHolders.FirstOrDefault(item => item.CardNode != null);
        holder?.EmitSignal(NCardHolder.SignalName.Pressed, holder);
        return true;
    }

    private bool TryCrystalSphere()
    {
        Node? root = NGame.Instance;
        if (root == null)
        {
            return false;
        }

        foreach (NCrystalSphereScreen screen in FindAll<NCrystalSphereScreen>(root))
        {
            if (!GodotObject.IsInstanceValid(screen) || !screen.IsInsideTree())
            {
                continue;
            }

            NProceedButton? proceed = FindAll<NProceedButton>(screen)
                .FirstOrDefault(button => button.Visible && button.IsEnabled);
            if (proceed != null)
            {
                proceed.ForceClick();
                return true;
            }

            NCrystalSphereCell? cell = FindAll<NCrystalSphereCell>(screen)
                .FirstOrDefault(item => item.Visible && item.IsEnabled);
            cell?.ForceClick();
            return true;
        }

        return false;
    }

    private void TryEvent()
    {
        NRun? run = NRun.Instance;
        if (run == null)
        {
            return;
        }

        EventUiAlign.RefreshIfMissing();
        List<NEventOptionButton> options = FindAll<NEventOptionButton>(run)
            .Where(button => button.Visible && button.Option != null && !button.Option.IsLocked)
            .ToList();
        if (options.Count == 0)
        {
            return;
        }

        NEventOptionButton choice = options.FirstOrDefault(button => button.Option.IsProceed) ?? options[0];
        choice.ForceClick();
    }

    private void TryProceed()
    {
        if (ReloadGuards.IsReloading || RelaySlReloader.IsReloading || CombatReplayRebuild.IsReplaying)
        {
            return;
        }

        NRun? run = NRun.Instance;
        if (run == null)
        {
            return;
        }

        RevealCoveredOverlays();
        if (TryCardSelect())
        {
            return;
        }

        foreach (NProceedButton button in FindAll<NProceedButton>(run))
        {
            if (button.IsEnabled && button.IsInsideTree())
            {
                button.ForceClick();
                break;
            }
        }

        NRestSiteRoom? rest = NRestSiteRoom.Instance;
        if (NMapScreen.Instance?.IsOpen != true &&
            rest?.ProceedButton != null &&
            rest.ProceedButton.IsEnabled)
        {
            rest.ProceedButton.ForceClick();
        }

        if (!HasBlockingOverlay() &&
            NMapScreen.Instance?.IsOpen != true &&
            !CombatManager.Instance.IsInProgress)
        {
            RunManager.Instance.Proceed();
            NMapScreen.Instance?.SetTravelEnabled(true);
            NMapScreen.Instance?.Open();
        }
    }

    private void TryMapVote(int index = -1)
    {
        if (NCombatRoom.Instance != null)
        {
            return;
        }

        NMapScreen? map = NMapScreen.Instance;
        if (map == null || !map.IsOpen || !map.IsTravelEnabled)
        {
            return;
        }

        MapCoord? current = RunManager.Instance.State?.CurrentMapCoord;
        if (index < 0 && _votedFrom.HasValue && current.HasValue && _votedFrom.Value.Equals(current.Value))
        {
            return;
        }

        MapPointType? pointType = RunManager.Instance.State?.CurrentMapPoint?.PointType;
        if (index < 0 && pointType is MapPointType.Monster or MapPointType.Elite or MapPointType.Boss)
        {
            if (!_combatCoord.HasValue || !current.HasValue || !_combatCoord.Value.Equals(current.Value))
            {
                return;
            }
        }

        List<NMapPoint> points = FindAll<NMapPoint>(map)
            .Where(point => point.State == MapPointState.Travelable)
            .ToList();
        if (points.Count == 0)
        {
            return;
        }

        NMapPoint choice = index >= 0 && index < points.Count
            ? points[index]
            : points.FirstOrDefault(point => point.Point.PointType == MapPointType.Monster) ?? points[0];
        _votedFrom = current;
        choice.ForceClick();
    }

    private void TryClickAncientDialogue()
    {
        NRun? run = NRun.Instance;
        if (run == null)
        {
            return;
        }

        foreach (NAncientDialogueHitbox hitbox in FindAll<NAncientDialogueHitbox>(run))
        {
            if (GodotObject.IsInstanceValid(hitbox) && hitbox.Visible && hitbox.IsEnabled)
            {
                hitbox.ForceClick();
                return;
            }
        }
    }

    private void HandleCommand()
    {
        string path = RelayDebugHarness.CommandPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || _cmdBusy)
        {
            return;
        }

        string raw;
        try
        {
            using FileStream stream = new(path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite);
            using StreamReader reader = new(stream);
            raw = reader.ReadToEnd().Trim();
        }
        catch (IOException)
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(raw) || raw == _lastCommand)
        {
            return;
        }

        if (ReloadGuards.IsReloading || RelaySlReloader.IsReloading || CombatReplayRebuild.IsReplaying)
        {
            return;
        }

        _lastCommand = raw;
        string seq = string.Empty;
        string command = raw;
        int split = raw.IndexOf(' ');
        if (split > 0 && raw[..split].All(char.IsDigit))
        {
            seq = raw[..split];
            command = raw[(split + 1)..].Trim();
        }

        RelayLog.Warn($"调试指令: {command}");
        _cmdBusy = true;
        _ = ExecuteCommandAsync(seq, command);
    }

    private async Task ExecuteCommandAsync(string seq, string command)
    {
        try
        {
            await DispatchCommandAsync(command);
            _lastCmdOk = true;
            _lastCmdError = string.Empty;
        }
        catch (Exception error)
        {
            _lastCmdOk = false;
            _lastCmdError = error.Message;
            RelayLog.Warn($"调试指令失败: {error.Message}");
        }
        finally
        {
            _lastCmdSeq = seq;
            _cmdBusy = false;
            WriteStatus();
        }
    }

    private async Task DispatchCommandAsync(string command)
    {
        string[] parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return;
        }

        string name = parts[0].ToLowerInvariant();
        string arg = parts.Length > 1 ? parts[1] : string.Empty;
        int index = 0;
        if (parts.Length > 1)
        {
            int.TryParse(parts[1], out index);
        }

        switch (name)
        {
            case "drop-udp":
                RelayLink? dropLink = CurrentHost()?.Link ?? CurrentClient()?.Link;
                dropLink?.DebugDropUdp();
                if (dropLink != null)
                {
                    await dropLink.EnsureTcpFallbackAsync();
                }

                break;
            case "abort-link":
                CurrentClient()?.DebugAbort();
                CurrentHost()?.DebugAbort();
                break;
            case "disconnect":
                RunManager.Instance.NetService?.Disconnect(NetError.Timeout, now: true);
                break;
            case "desync-hp":
                InjectHpDesync();
                break;
            case "checksum-now":
                ForceChecksum();
                break;
            case "end-turn":
            case "cancel-end-turn":
                TryEndTurn();
                break;
            case "play":
                await PlayCardAsync(index);
                break;
            case "console":
                RunConsole(command.Length > 8 ? command[8..].Trim() : string.Empty);
                break;
            case "room":
                RunConsole("room " + arg);
                break;
            case "event":
                RunConsole("event " + arg);
                break;
            case "fight":
                RunConsole("fight " + arg);
                break;
            case "win":
                RunConsole("win");
                break;
            case "gold":
                RunConsole("gold " + (string.IsNullOrWhiteSpace(arg) ? "300" : arg));
                break;
            case "heal":
                RunConsole("heal " + (string.IsNullOrWhiteSpace(arg) ? "20" : arg));
                break;
            case "damage":
                ApplyDamage(string.IsNullOrWhiteSpace(arg) ? "10" : arg);
                break;
            case "choose-event":
                await ClickEventAsync(index);
                break;
            case "proceed":
                TryProceed();
                break;
            case "vote":
                TryMapVote(parts.Length > 1 ? index : 0);
                break;
            case "choose-card":
                if (!TryCardSelect())
                {
                    TryProceed();
                    if (!TryCardSelect())
                    {
                        throw new InvalidOperationException("当前没有选牌界面.");
                    }
                }

                break;
            case "shop-open":
                OpenShop();
                break;
            case "buy":
                await BuyAsync(string.IsNullOrWhiteSpace(arg) ? "card" : arg);
                break;
            case "chest":
                OpenChest();
                break;
            case "relic":
                PickRelic(index);
                break;
            case "rest":
                ClickRest(string.IsNullOrWhiteSpace(arg) ? "REST" : arg);
                break;
            case "potion":
                if (parts.Length > 1 && !parts[1].Equals("ally", StringComparison.OrdinalIgnoreCase))
                {
                    await UseNamedPotionAsync(
                        parts[1],
                        parts.Length > 2 && parts[2].Equals("ally", StringComparison.OrdinalIgnoreCase));
                }
                else
                {
                    UsePotion(parts.Length > 1 && parts[1].Equals("ally", StringComparison.OrdinalIgnoreCase));
                }

                break;
            case "give-potion":
                await FreePotionSlotAsync();
                string potionId = string.IsNullOrWhiteSpace(arg) ? "FLEX_POTION" : arg;
                RunConsole("potion " + potionId);
                await WaitForPotionAsync(potionId);
                break;
            case "sl":
                RelaySlCoordinator.RequestManualSl();
                break;
            case "sl-vote":
                ClickSlConfirm(!arg.Equals("no", StringComparison.OrdinalIgnoreCase));
                break;
            case "host":
                _hostStarted = false;
                TryHostRoom();
                break;
            case "join":
                _joinStarted = false;
                TryJoinRoom();
                break;
            case "ready":
                _readySent = false;
                NCharacterSelectScreen? select = FindSelect();
                if (select != null)
                {
                    TryEmbark(select);
                }

                break;
            default:
                throw new InvalidOperationException("未知调试指令: " + command);
        }
    }

    private async Task PlayCardAsync(int index)
    {
        Player? me = LocalContext.GetMe(RunManager.Instance.DebugOnlyGetState());
        if (me?.PlayerCombatState == null || me.PlayerCombatState.Phase != PlayerTurnPhase.Play)
        {
            throw new InvalidOperationException("当前不能出牌.");
        }

        List<CardModel> playable = PileType.Hand.GetPile(me).Cards
            .Where(card => card.CanPlay())
            .ToList();
        if (playable.Count == 0)
        {
            throw new InvalidOperationException("没有可打出的手牌.");
        }

        CardModel card = playable[Math.Clamp(index, 0, playable.Count - 1)];
        Creature? target = ResolveTarget(card);
        if (!card.CanPlayTargeting(target) || !card.TryManualPlay(target))
        {
            throw new InvalidOperationException("出牌失败.");
        }

        DateTime deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline)
        {
            bool stillInHand = PileType.Hand.GetPile(me).Cards.Contains(card);
            bool executorIdle = RunManager.Instance?.ActionExecutor.IsRunning != true;
            if (!stillInHand && executorIdle)
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new InvalidOperationException("出牌后等待结算超时.");
    }

    private static Creature? ResolveTarget(CardModel card)
    {
        ICombatState? combat = card.CombatState;
        if (combat == null)
        {
            return null;
        }

        return card.TargetType switch
        {
            TargetType.AnyEnemy => combat.HittableEnemies.FirstOrDefault(),
            TargetType.AnyAlly or TargetType.AnyPlayer => combat.PlayerCreatures.FirstOrDefault(creature => creature.IsAlive),
            _ => null
        };
    }

    private void ApplyDamage(string arg)
    {
        if (CombatManager.Instance.IsInProgress)
        {
            RunConsole("damage " + arg);
            return;
        }

        string[] parts = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || !int.TryParse(parts[0], out int amount) || amount < 0)
        {
            throw new InvalidOperationException("伤害数值无效.");
        }

        Player? me = LocalContext.GetMe(RunManager.Instance?.State);
        if (me?.Creature == null)
        {
            throw new InvalidOperationException("当前没有可受伤的角色.");
        }

        me.Creature.LoseHpInternal(amount);
        RelayMessageHub.SendDebugHp(me.NetId, me.Creature.CurrentHp);
        RelayLog.Info($"非战斗扣血 {amount}, 当前 {me.Creature.CurrentHp}.");
    }

    private void RunConsole(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidOperationException("控制台指令为空.");
        }

        _console ??= new DevConsole(true);
        CmdResult result = _console.ProcessCommand(text);
        if (!result.success)
        {
            throw new InvalidOperationException(result.msg ?? "控制台指令失败.");
        }
    }

    private static async Task ClickEventAsync(int index)
    {
        NRun? run = NRun.Instance;
        if (run == null)
        {
            throw new InvalidOperationException("当前不在局里.");
        }

        for (int attempt = 0; attempt < 20; attempt++)
        {
            EventUiAlign.RefreshIfMissing();
            List<NEventOptionButton> options = FindAll<NEventOptionButton>(run)
                .Where(button => button.Visible && button.Option != null && !button.Option.IsLocked)
                .ToList();
            if (options.Count > 0)
            {
                options[Math.Clamp(index, 0, options.Count - 1)].ForceClick();
                return;
            }

            await Task.Delay(150);
            run = NRun.Instance ?? run;
        }

        if (EventUiAlign.TryChooseLocalOption(index))
        {
            return;
        }

        throw new InvalidOperationException("当前没有事件选项.");
    }

    private static void OpenShop()
    {
        NMerchantRoom? room = NMerchantRoom.Instance;
        if (room == null)
        {
            throw new InvalidOperationException("当前不在商店.");
        }

        room.OpenInventory();
    }

    private async Task BuyAsync(string kind)
    {
        OpenShop();
        await Task.Delay(400);
        NMerchantRoom room = NMerchantRoom.Instance ?? throw new InvalidOperationException("当前不在商店.");
        MerchantInventory inventory = room.Inventory.Inventory ?? throw new InvalidOperationException("商店货架未打开.");
        if (kind.Equals("potion", StringComparison.OrdinalIgnoreCase))
        {
            await FreePotionSlotAsync();
        }

        NMerchantSlot? slot = kind.ToLowerInvariant() switch
        {
            "relic" => room.Inventory.GetAllSlots().OfType<NMerchantRelic>()
                .FirstOrDefault(item => item.Entry.IsStocked && item.Entry.EnoughGold),
            "potion" => room.Inventory.GetAllSlots().OfType<NMerchantPotion>()
                .FirstOrDefault(item => item.Entry.IsStocked && item.Entry.EnoughGold),
            "remove" => room.Inventory.GetAllSlots().OfType<NMerchantCardRemoval>()
                .FirstOrDefault(item => item.Entry.IsStocked && item.Entry.EnoughGold),
            _ => room.Inventory.GetAllSlots().OfType<NMerchantCard>()
                .FirstOrDefault(item => item.Entry.IsStocked && item.Entry.EnoughGold)
        };
        if (slot == null)
        {
            throw new InvalidOperationException("没有可购买的 " + kind + ".");
        }

        bool bought = await RunManager.Instance.MerchantSynchronizer.PurchaseLocalEntry(slot.Entry);
        if (!bought)
        {
            await Task.Delay(400);
            bought = !slot.Entry.IsStocked ||
                     await RunManager.Instance.MerchantSynchronizer.PurchaseLocalEntry(slot.Entry);
        }

        if (!bought)
        {
            throw new InvalidOperationException("购买 " + kind + " 失败.");
        }
    }

    private static async Task FreePotionSlotAsync()
    {
        Player? me = LocalContext.GetMe(RunManager.Instance.State) ??
                     LocalContext.GetMe(RunManager.Instance.DebugOnlyGetState());
        if (me == null)
        {
            return;
        }

        int guard = 0;
        while (!me.HasOpenPotionSlots && me.Potions.Any() && guard++ < 8)
        {
            PotionModel potion = me.Potions.First();
            int slot = -1;
            for (int i = 0; i < me.PotionSlots.Count; i++)
            {
                if (ReferenceEquals(me.PotionSlots[i], potion))
                {
                    slot = i;
                    break;
                }
            }

            if (slot < 0)
            {
                break;
            }

            RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(
                new DiscardPotionGameAction(me, (uint)slot, CombatManager.Instance.IsInProgress));
            DateTime deadline = DateTime.UtcNow.AddSeconds(3);
            while (!me.HasOpenPotionSlots && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50);
            }
        }
    }

    private static async Task WaitForPotionAsync(string potionId)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline)
        {
            Player? me = LocalContext.GetMe(RunManager.Instance.State) ??
                         LocalContext.GetMe(RunManager.Instance.DebugOnlyGetState());
            if (me?.Potions.Any(item => item.Id.Entry.Equals(potionId, StringComparison.OrdinalIgnoreCase)) == true)
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new InvalidOperationException("给予药水后仍未持有 " + potionId + ".");
    }

    private static void OpenChest()
    {
        NTreasureRoom? room = NRun.Instance?.TreasureRoom;
        NClickableControl? chest = room?.GetNodeOrNull<NClickableControl>("%Chest");
        if (chest == null)
        {
            throw new InvalidOperationException("当前没有宝箱.");
        }

        chest.ForceClick();
    }

    private static void PickRelic(int index)
    {
        NRun? run = NRun.Instance;
        if (run == null)
        {
            throw new InvalidOperationException("当前不在局里.");
        }

        List<NTreasureRoomRelicHolder> holders = FindAll<NTreasureRoomRelicHolder>(run)
            .Where(holder => holder.IsEnabled && holder.IsVisibleInTree())
            .ToList();
        if (holders.Count == 0)
        {
            throw new InvalidOperationException("当前没有可选遗物.");
        }

        holders[Math.Clamp(index, 0, holders.Count - 1)].ForceClick();
    }

    private static void ClickRest(string optionId)
    {
        NRun? run = NRun.Instance;
        if (run == null)
        {
            throw new InvalidOperationException("当前不在局里.");
        }

        string wanted = NormalizeRestOption(optionId);
        NRestSiteButton? button = FindAll<NRestSiteButton>(run)
            .FirstOrDefault(item =>
                item.Visible &&
                item.Option != null &&
                item.Option.IsEnabled &&
                item.Option.OptionId.Equals(wanted, StringComparison.OrdinalIgnoreCase));
        if (button == null)
        {
            throw new InvalidOperationException("找不到火堆选项 " + optionId + ".");
        }

        button.ForceClick();
    }

    private static string NormalizeRestOption(string optionId)
    {
        if (optionId.Equals("REST", StringComparison.OrdinalIgnoreCase))
        {
            return "HEAL";
        }

        return optionId;
    }

    private static void UsePotion(bool ally)
    {
        Player? me = LocalContext.GetMe(RunManager.Instance.DebugOnlyGetState());
        PotionModel? potion = ally
            ? me?.Potions.FirstOrDefault(item => item.TargetType is TargetType.AnyPlayer or TargetType.AnyAlly)
            : me?.Potions.FirstOrDefault();
        if (me == null || potion == null)
        {
            throw new InvalidOperationException(ally ? "当前没有可给队友的药水." : "当前没有药水.");
        }

        Creature? target = ally
            ? me.Creature.CombatState?.PlayerCreatures.FirstOrDefault(creature => creature.IsAlive && creature != me.Creature)
            : potion.TargetType == TargetType.AnyEnemy
                ? me.Creature.CombatState?.HittableEnemies.FirstOrDefault()
                : potion.TargetType == TargetType.TargetedNoCreature
                    ? null
                    : me.Creature;
        potion.EnqueueManualUse(target);
    }

    private static async Task UseNamedPotionAsync(string potionId, bool ally)
    {
        Player? me = LocalContext.GetMe(RunManager.Instance.DebugOnlyGetState());
        PotionModel? potion = me?.Potions.FirstOrDefault(item =>
            item.Id.Entry.Equals(potionId, StringComparison.OrdinalIgnoreCase));
        if (me == null || potion == null)
        {
            throw new InvalidOperationException("当前没有药水 " + potionId + ".");
        }

        Creature? target = ally
            ? me.Creature.CombatState?.PlayerCreatures.FirstOrDefault(creature => creature.IsAlive && creature != me.Creature)
            : potion.TargetType == TargetType.AnyEnemy
                ? me.Creature.CombatState?.HittableEnemies.FirstOrDefault()
                : potion.TargetType == TargetType.TargetedNoCreature
                    ? null
                    : me.Creature;
        potion.EnqueueManualUse(target);
        DateTime deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline && me.Potions.Contains(potion))
        {
            await Task.Delay(50);
        }
    }

    private static void ClickSlConfirm(bool approved)
    {
        NGame? game = NGame.Instance;
        if (game == null || !GodotObject.IsInstanceValid(game))
        {
            throw new InvalidOperationException("当前没有 SL 确认框.");
        }

        Node? layer = game.FindChild("Sts2RelaySlConfirmLayer", recursive: true, owned: false);
        if (layer == null || !GodotObject.IsInstanceValid(layer))
        {
            throw new InvalidOperationException("当前没有 SL 确认框.");
        }

        string wanted = approved ? "确定" : "取消";
        Button? button = FindAll<Button>(layer).FirstOrDefault(item => item.Text == wanted);
        if (button == null)
        {
            throw new InvalidOperationException("找不到 SL 确认按钮 " + wanted + ".");
        }

        button.EmitSignal(BaseButton.SignalName.Pressed);
    }

    private static void TryEndTurn()
    {
        NEndTurnButton? button = NCombatRoom.Instance?.Ui?.EndTurnButton;
        if (button == null || !GodotObject.IsInstanceValid(button))
        {
            throw new InvalidOperationException("当前没有结束回合按钮.");
        }

        button.CallReleaseLogic();
        RelayLog.Info("调试: 已请求结束回合.");
    }

    private void WriteStatus()
    {
        string path = RelayDebugHarness.StatusPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            RelayNetHost? host = CurrentHost();
            RelayNetClient? client = CurrentClient();
            RelayLink? link = host?.Link ?? client?.Link;
            RunState? state = RunManager.Instance?.State;
            Player? me = null;
            try
            {
                me = state == null ? null : LocalContext.GetMe(state);
            }
            catch
            {
            }

            List<Dictionary<string, object?>> players = new();
            if (state?.Players != null)
            {
                foreach (Player player in state.Players)
                {
                    MapVote? vote = null;
                    try
                    {
                        vote = RunManager.Instance?.MapSelectionSynchronizer.GetVote(player);
                    }
                    catch
                    {
                    }

                    players.Add(new Dictionary<string, object?>
                    {
                        ["netId"] = player.NetId,
                        ["character"] = player.Character?.Id.Entry ?? string.Empty,
                        ["hp"] = player.Creature?.CurrentHp ?? 0,
                        ["maxHp"] = player.Creature?.MaxHp ?? 0,
                        ["block"] = player.Creature?.Block ?? 0,
                        ["gold"] = player.Gold,
                        ["energy"] = player.PlayerCombatState?.Energy ?? 0,
                        ["hand"] = player.PlayerCombatState?.Hand.Cards.Count ?? 0,
                        ["deck"] = player.Deck.Cards.Count,
                        ["relics"] = player.Relics.Select(relic => relic.Id.Entry).ToArray(),
                        ["potions"] = player.Potions.Select(potion => potion.Id.Entry).ToArray(),
                        ["endedTurn"] = CombatManager.Instance.IsInProgress && CombatManager.Instance.IsPlayerReadyToEndTurn(player),
                        ["turn"] = player.PlayerCombatState?.TurnNumber ?? 0,
                        ["phase"] = player.PlayerCombatState?.Phase.ToString() ?? string.Empty,
                        ["mapVote"] = vote.HasValue ? $"{vote.Value.coord.col},{vote.Value.coord.row}" : string.Empty
                    });
                }
            }

            List<string> eventOptions = new();
            if (NRun.Instance != null)
            {
                eventOptions = FindAll<NEventOptionButton>(NRun.Instance)
                    .Where(button => button.Visible && button.Option != null && !button.Option.IsLocked)
                    .Select(button => button.Option.TextKey)
                    .ToList();
                if (eventOptions.Count == 0 &&
                    FindAll<NFakeMerchant>(NRun.Instance).Any(node => GodotObject.IsInstanceValid(node) && node.Visible))
                {
                    eventOptions.Add("FAKE_MERCHANT.PROCEED");
                }
            }

            bool teammateDisconnected = false;
            if (NRun.Instance != null)
            {
                foreach (NMultiplayerPlayerState portrait in FindAll<NMultiplayerPlayerState>(NRun.Instance))
                {
                    TextureRect? indicator = portrait.GetNodeOrNull<TextureRect>("%DisconnectedIndicator");
                    if (indicator != null && indicator.Visible)
                    {
                        teammateDisconnected = true;
                        break;
                    }
                }
            }

            var payload = new Dictionary<string, object?>
            {
                ["role"] = RelayDebugHarness.Role,
                ["drive"] = RelayDebugHarness.Drive,
                ["phase"] = _phase,
                ["roomCode"] = link?.RoomCode ?? string.Empty,
                ["roomId"] = link?.RoomId ?? string.Empty,
                ["mode"] = link?.Mode.ToString() ?? string.Empty,
                ["controlAlive"] = link?.IsControlAlive ?? false,
                ["inCombat"] = CombatManager.Instance.IsInProgress,
                ["inRun"] = RunManager.Instance?.IsInProgress ?? false,
                ["hold"] = ReloadGuards.IsReloading || RelaySlReloader.IsReloading || CombatReplayRebuild.IsReplaying
                    ? HoldKind.SceneReloading.ToString()
                    : RelaySlCoordinator.AutoPending
                        ? HoldKind.TransportPaused.ToString()
                        : SessionCoordinator.Current.ToString(),
                ["netType"] = CurrentService()?.Type.ToString() ?? string.Empty,
                ["connected"] = CurrentService()?.IsConnected ?? false,
                ["serverPort"] = RelayConfig.ServerPort,
                ["nickname"] = RelayConfig.EffectiveNickname,
                ["netId"] = me?.NetId ?? RelayConfig.GetOrCreateClientNetId(),
                ["act"] = state?.CurrentActIndex ?? -1,
                ["roomType"] = state?.CurrentRoom?.RoomType.ToString() ?? string.Empty,
                ["eventId"] = state?.CurrentRoom is EventRoom eventRoom ? eventRoom.CanonicalEvent?.Id.Entry ?? string.Empty : string.Empty,
                ["mapOpen"] = NMapScreen.Instance?.IsOpen ?? false,
                ["overlay"] = NOverlayStack.Instance?.ScreenCount ?? 0,
                ["feedbackVisible"] = NGame.Instance?.FeedbackScreen is { } feedback &&
                    GodotObject.IsInstanceValid(feedback) &&
                    feedback.Visible,
                ["eventOptions"] = eventOptions,
                ["gold"] = me?.Gold ?? 0,
                ["hp"] = me?.Creature?.CurrentHp ?? 0,
                ["block"] = me?.Creature?.Block ?? 0,
                ["energy"] = me?.PlayerCombatState?.Energy ?? 0,
                ["hand"] = me?.PlayerCombatState?.Hand.Cards.Count ?? 0,
                ["playable"] = me?.PlayerCombatState?.Hand.Cards.Count(card => card.CanPlay()) ?? 0,
                ["deck"] = me?.Deck.Cards.Count ?? 0,
                ["turn"] = me?.PlayerCombatState?.TurnNumber ?? 0,
                ["playPhase"] = me?.PlayerCombatState?.Phase.ToString() ?? string.Empty,
                ["endedTurn"] = me != null && CombatManager.Instance.IsInProgress && CombatManager.Instance.IsPlayerReadyToEndTurn(me),
                ["relics"] = me?.Relics.Select(relic => relic.Id.Entry).ToArray() ?? Array.Empty<string>(),
                ["potions"] = me?.Potions.Select(potion => potion.Id.Entry).ToArray() ?? Array.Empty<string>(),
                ["players"] = players,
                ["teammateDisconnected"] = teammateDisconnected,
                ["lastCmdSeq"] = _lastCmdSeq,
                ["lastCmdOk"] = _lastCmdOk,
                ["lastCmdError"] = _lastCmdError,
                ["ticket"] = ReconnectTicketStore.Load() != null
            };

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
            File.Copy(temp, path, overwrite: true);
            File.Delete(temp);
        }
        catch (Exception error)
        {
            RelayLog.Warn($"调试状态写入失败: {error.Message}");
        }
    }

    private static void DismissModals()
    {
        DismissFeedbackScreens();

        NModalContainer? modal = NModalContainer.Instance;
        if (modal == null)
        {
            return;
        }

        if (FindAll<NErrorPopup>(modal).Any(popup => GodotObject.IsInstanceValid(popup)))
        {
            modal.Clear();
            RelayLog.Warn("调试编排关闭了错误弹窗.");
        }
    }

    private static void DismissFeedbackScreens()
    {
        NGame? game = NGame.Instance;
        if (game == null || !GodotObject.IsInstanceValid(game))
        {
            return;
        }

        List<NSendFeedbackScreen> screens = FindAll<NSendFeedbackScreen>(game);
        if (game.FeedbackScreen != null &&
            GodotObject.IsInstanceValid(game.FeedbackScreen) &&
            !screens.Contains(game.FeedbackScreen))
        {
            screens.Add(game.FeedbackScreen);
        }

        foreach (NSendFeedbackScreen feedback in screens)
        {
            if (!GodotObject.IsInstanceValid(feedback) || !feedback.Visible || !feedback.IsVisibleInTree())
            {
                continue;
            }

            try
            {
                feedback.Close();
            }
            catch (Exception error)
            {
                feedback._backButton?.ForceClick();
                RelayLog.Warn($"调试编排关闭反馈界面失败, 改点返回: {error.Message}");
            }

            if (feedback.Visible)
            {
                feedback.Visible = false;
                feedback.MouseFilter = Control.MouseFilterEnum.Ignore;
            }

            RelayLog.Warn("调试编排关闭了反馈界面.");
        }
    }

    private static NCharacterSelectScreen? FindSelect()
    {
        NMainMenu? menu = NGame.Instance?.MainMenu;
        if (menu?.SubmenuStack.Peek() is NCharacterSelectScreen select && select.Visible)
        {
            return select;
        }

        return NGame.Instance == null
            ? null
            : FindAll<NCharacterSelectScreen>(NGame.Instance).FirstOrDefault(item => item.Visible && item.IsVisibleInTree());
    }

    private static NJoinFriendScreen? FindJoinScreen()
    {
        NMainMenu? menu = NGame.Instance?.MainMenu;
        if (menu?.SubmenuStack.Peek() is NJoinFriendScreen join && join.Visible)
        {
            return join;
        }

        return NGame.Instance == null
            ? null
            : FindAll<NJoinFriendScreen>(NGame.Instance).FirstOrDefault(item => item.Visible && item.IsVisibleInTree());
    }

    private static RelayNetHost? CurrentHost()
    {
        INetGameService? service = CurrentService();
        return service is NetHostGameService host ? host.NetHost as RelayNetHost : null;
    }

    private static RelayNetClient? CurrentClient()
    {
        INetGameService? service = CurrentService();
        return service is NetClientGameService client ? client.NetClient as RelayNetClient : null;
    }

    private static void InjectHpDesync()
    {
        try
        {
            ulong netId = RunManager.Instance.NetService.NetId;
            Player? player = RunManager.Instance.State?.Players.FirstOrDefault(item => item.NetId == netId);
            if (player?.Creature == null)
            {
                RelayLog.Warn("调试: 无法注入血量分歧.");
                return;
            }

            int nextHp = Math.Max(1, player.Creature.CurrentHp - 1);
            player.Creature.SetCurrentHpInternal(nextHp);
            RelayLog.Warn($"调试: 已把本地血量改为 {nextHp}.");
        }
        catch (Exception error)
        {
            RelayLog.Warn($"调试: 注入血量分歧失败: {error.Message}");
        }
    }

    private static void ForceChecksum()
    {
        try
        {
            RunManager.Instance.ChecksumTracker.GenerateChecksum("debug-checksum", null);
            RelayLog.Warn("调试: 已强制生成校验和.");
        }
        catch (Exception error)
        {
            RelayLog.Warn($"调试: 强制校验和失败: {error.Message}");
        }
    }

    private static INetGameService? CurrentService()
    {
        NCharacterSelectScreen? select = FindSelect();
        if (select?.Lobby?.NetService != null)
        {
            return select.Lobby.NetService;
        }

        return RunManager.Instance?.NetService;
    }

    private static List<T> FindAll<T>(Node start) where T : Node
    {
        List<T> list = new();
        FindAllRecursive(start, list);
        return list;
    }

    private static void FindAllRecursive<T>(Node node, List<T> list) where T : Node
    {
        if (node is T match)
        {
            list.Add(match);
        }

        foreach (Node child in node.GetChildren())
        {
            FindAllRecursive(child, list);
        }
    }
}
