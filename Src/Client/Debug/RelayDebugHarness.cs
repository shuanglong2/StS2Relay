using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Runs;
using StS2Relay.Common;

namespace StS2Relay.Client;

internal static class RelayDebugHarness
{
    private static RelayDebugPump? _pump;

    public static bool Enabled { get; private set; }
    public static string Role { get; private set; } = string.Empty;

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
            RelayLog.Info($"调试编排已启动, 角色 {Role}.");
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
    private bool _joinStarted;
    private bool _readySent;
    private string _lastCommand = string.Empty;
    private string _phase = "boot";
    private readonly HashSet<ulong> _clickedCards = new();
    private ulong _cardScreenId;
    private MapCoord? _votedFrom;
    private MapCoord? _combatCoord;

    public override void _Process(double delta)
    {
        _elapsed += delta;
        if (_elapsed < _nextTick)
        {
            return;
        }

        _nextTick = _elapsed + 0.4;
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
        if (CombatManager.Instance.IsInProgress)
        {
            _phase = "combat";
            _combatCoord = RunManager.Instance.State?.CurrentMapCoord;
            ReconnectRunner.SaveTicket();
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
            _phase = "run";
            if (TryCardSelect())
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
            _phase = NGame.Instance?.MainMenu?.SubmenuStack.Peek() is NCharacterSelectScreen
                ? "character_select"
                : "hosting";
        }
    }

    private void TryJoinRoom()
    {
        if (_joinStarted)
        {
            return;
        }

        NJoinFriendScreen? screen = FindJoinScreen();
        if (screen == null)
        {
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
                    if (FindSelect() == null)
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
        if (embark == null)
        {
            return;
        }

        if (_readySent)
        {
            return;
        }

        _readySent = true;
        embark.ForceClick();
        RelayLog.Info("调试: 角色选择已准备.");
    }

    private bool TryCardSelect()
    {
        Node? root = NGame.Instance;
        if (root == null)
        {
            return false;
        }

        foreach (NChooseACardSelectionScreen choose in FindAll<NChooseACardSelectionScreen>(root))
        {
            if (!GodotObject.IsInstanceValid(choose) || !choose.Visible || !choose.IsVisibleInTree())
            {
                continue;
            }

            NGridCardHolder? card = FindAll<NGridCardHolder>(choose)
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

    private void TryEvent()
    {
        NRun? run = NRun.Instance;
        if (run == null)
        {
            return;
        }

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
        NRun? run = NRun.Instance;
        if (run == null)
        {
            return;
        }

        foreach (NProceedButton button in FindAll<NProceedButton>(run))
        {
            if (button.Visible && button.IsEnabled)
            {
                button.ForceClick();
                return;
            }
        }
    }

    private void TryMapVote()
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
        if (_votedFrom.HasValue && current.HasValue && _votedFrom.Value.Equals(current.Value))
        {
            return;
        }

        MapPointType? pointType = RunManager.Instance.State?.CurrentMapPoint?.PointType;
        if (pointType is MapPointType.Monster or MapPointType.Elite or MapPointType.Boss)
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

        NMapPoint choice = points.FirstOrDefault(point => point.Point.PointType == MapPointType.Monster) ?? points[0];
        _votedFrom = current;
        choice.ForceClick();
    }

    private void HandleCommand()
    {
        string path = RelayDebugHarness.CommandPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return;
        }

        string command = File.ReadAllText(path).Trim();
        if (string.IsNullOrWhiteSpace(command) || command == _lastCommand)
        {
            return;
        }

        _lastCommand = command;
        RelayLog.Warn($"调试指令: {command}");
        switch (command)
        {
            case "drop-udp":
                CurrentHost()?.DebugDropUdp();
                CurrentClient()?.DebugDropUdp();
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
                TryEndTurn();
                break;
        }
    }

    private static void TryEndTurn()
    {
        NEndTurnButton? button = NCombatRoom.Instance?.Ui?.EndTurnButton;
        if (button == null || !GodotObject.IsInstanceValid(button))
        {
            RelayLog.Warn("调试: 当前没有结束回合按钮.");
            return;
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

        RelayNetHost? host = CurrentHost();
        RelayNetClient? client = CurrentClient();
        RelayLink? link = host?.Link ?? client?.Link;
        var payload = new Dictionary<string, object?>
        {
            ["role"] = RelayDebugHarness.Role,
            ["phase"] = _phase,
            ["roomCode"] = link?.RoomCode ?? string.Empty,
            ["roomId"] = link?.RoomId ?? string.Empty,
            ["mode"] = link?.Mode.ToString() ?? string.Empty,
            ["controlAlive"] = link?.IsControlAlive ?? false,
            ["inCombat"] = CombatManager.Instance.IsInProgress,
            ["hold"] = SessionCoordinator.Current.ToString(),
            ["netType"] = CurrentService()?.Type.ToString() ?? string.Empty,
            ["connected"] = CurrentService()?.IsConnected ?? false
        };

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void DismissModals()
    {
        NModalContainer? modal = NModalContainer.Instance;
        if (modal == null)
        {
            return;
        }

        foreach (NErrorPopup popup in FindAll<NErrorPopup>(modal))
        {
            popup.YesButton?.ForceClick();
        }
    }

    private static NCharacterSelectScreen? FindSelect()
    {
        NMainMenu? menu = NGame.Instance?.MainMenu;
        if (menu?.SubmenuStack.Peek() is NCharacterSelectScreen select)
        {
            return select;
        }

        return NGame.Instance == null ? null : FindAll<NCharacterSelectScreen>(NGame.Instance).FirstOrDefault();
    }

    private static NJoinFriendScreen? FindJoinScreen()
    {
        NMainMenu? menu = NGame.Instance?.MainMenu;
        if (menu?.SubmenuStack.Peek() is NJoinFriendScreen join)
        {
            return join;
        }

        return NGame.Instance == null ? null : FindAll<NJoinFriendScreen>(NGame.Instance).FirstOrDefault();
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
