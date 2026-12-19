using System.Text.Json;
using Godot;
using HarmonyLib;
using StS2Relay.Common;
using MegaCrit.Sts2.addons.mega_text;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;

namespace StS2Relay.Client;

internal static class RelayJoinScreen
{
    private static int _joinInProgress;

    [HarmonyPatch(typeof(NJoinFriendScreen), "OnSubmenuOpened")]
    private static class OnSubmenuOpenedPatch
    {
        private static bool Prefix(NJoinFriendScreen __instance)
        {
            if (!OwnsJoinScreen())
            {
                return true;
            }

            SetTitle(__instance, TitleForMode());
            __instance.GetNode<Control>("%LoadingOverlay").Visible = false;
            _ = TaskHelper.RunSafely(ShowForModeAsync(__instance));
            return false;
        }
    }

    [HarmonyPatch(typeof(NJoinFriendScreen), "ShowFriends")]
    private static class ShowFriendsPatch
    {
        private static bool Prefix(NJoinFriendScreen __instance, ref Task __result)
        {
            if (!OwnsJoinScreen())
            {
                return true;
            }
            __result = ShowForModeAsync(__instance);
            return false;
        }
    }

    private static bool OwnsJoinScreen() =>
        ModGuard.AllowsGameplay &&
        RelayConfig.Enabled &&
        RelayConfig.Mode != LinkMode.Steam &&
        (RelayConfig.Mode != LinkMode.Relay || RelayConfig.IsUsable);

    private static string TitleForMode() => RelayConfig.Mode switch
    {
        LinkMode.Lan => "局域网房间",
        LinkMode.Direct => "直连 IP",
        _ => "选择服务器上的房间"
    };

    private static Task ShowForModeAsync(NJoinFriendScreen screen) => RelayConfig.Mode switch
    {
        LinkMode.Lan => ShowLanAsync(screen),
        LinkMode.Direct => ShowDirectAsync(screen),
        _ => ShowRoomsAsync(screen)
    };

    private static async Task ShowLanAsync(NJoinFriendScreen screen)
    {
        Control buttonContainer = screen.GetNode<Control>("%ButtonContainer");
        Control indicator = screen.GetNode<Control>("%LoadingIndicator");
        MegaLabel noRooms = screen.GetNode<MegaLabel>("%NoFriendsText");
        indicator.Visible = true;
        noRooms.Visible = false;
        ClearButtons(buttonContainer);
        IReadOnlyList<LanRoom> rooms;
        try
        {
            rooms = await LanBeacon.DiscoverAsync(CancellationToken.None);
        }
        catch (Exception error)
        {
            RelayLog.Warn($"局域网扫描失败: {error.Message}");
            rooms = Array.Empty<LanRoom>();
        }

        if (!GodotObject.IsInstanceValid(screen) || !screen.IsInsideTree())
        {
            return;
        }

        foreach (LanRoom room in rooms)
        {
            ulong displayId = DisplayId(room.Host, room.Port);
            RelayNameDirectory.Register(displayId, room.Name);
            NJoinFriendButton button = NJoinFriendButton.Create(displayId);
            buttonContainer.AddChild(button);
            LanRoom captured = room;
            button.Connect(
                NClickableControl.SignalName.Released,
                Callable.From<NButton>(_ => BeginDirectJoin(screen, captured.Host, captured.Port)));
        }

        FinishList(indicator, noRooms, buttonContainer, rooms.Count == 0 ? "没有发现局域网房间" : "局域网房间无法显示");
    }

    private static async Task ShowDirectAsync(NJoinFriendScreen screen)
    {
        Control buttonContainer = screen.GetNode<Control>("%ButtonContainer");
        Control indicator = screen.GetNode<Control>("%LoadingIndicator");
        MegaLabel noRooms = screen.GetNode<MegaLabel>("%NoFriendsText");
        indicator.Visible = false;
        ClearButtons(buttonContainer);
        string host = RelayConfig.DirectHost;
        int port = RelayConfig.DirectPort;
        if (string.IsNullOrWhiteSpace(host))
        {
            noRooms.SetTextAutoSize("请先在联机设置里填写直连地址.");
            noRooms.Visible = true;
            return;
        }

        ulong displayId = DisplayId(host, port);
        RelayNameDirectory.Register(displayId, host + ":" + port.ToString());
        NJoinFriendButton button = NJoinFriendButton.Create(displayId);
        buttonContainer.AddChild(button);
        button.Connect(
            NClickableControl.SignalName.Released,
            Callable.From<NButton>(_ => BeginDirectJoin(screen, host, port)));
        noRooms.Visible = false;
        ActiveScreenContext.Instance.Update();
        if (button is Control focus)
        {
            focus.TryGrabFocus();
        }

        await Task.CompletedTask;
    }

    private static void BeginDirectJoin(NJoinFriendScreen screen, string host, int port)
    {
        if (Interlocked.CompareExchange(ref _joinInProgress, 1, 0) != 0)
        {
            return;
        }

        _ = JoinDirectAsync(screen, host, port);
    }

    private static async Task JoinDirectAsync(NJoinFriendScreen screen, string host, int port)
    {
        try
        {
            ulong netId = RelayConfig.GetOrCreateClientNetId();
            RelayNameDirectory.Register(netId, RelayConfig.EffectiveNickname);
            DirectClientInitializer initializer = new(host, port, netId);
            await screen.JoinGameAsync(initializer);
        }
        catch (Exception error)
        {
            RelayLog.Error($"加入 {host}:{port} 失败: {error}");
        }
        finally
        {
            Interlocked.Exchange(ref _joinInProgress, 0);
        }
    }

    private static ulong DisplayId(string host, int port)
    {
        ulong hash = 2166136261;
        foreach (char character in host + ":" + port.ToString())
        {
            hash = (hash ^ character) * 16777619;
        }

        hash &= 0x7fff_ffff_ffff_fffeUL;
        return hash < 2 ? 2 : hash;
    }

    private static void ClearButtons(Control buttonContainer)
    {
        foreach (Node child in buttonContainer.GetChildren())
        {
            child.QueueFree();
        }
    }

    private static void FinishList(
        Control indicator,
        MegaLabel noRooms,
        Control buttonContainer,
        string emptyText)
    {
        indicator.Visible = false;
        if (buttonContainer.GetChildCount() == 0)
        {
            noRooms.SetTextAutoSize(emptyText);
            noRooms.Visible = true;
            return;
        }

        noRooms.Visible = false;
        ActiveScreenContext.Instance.Update();
        if (buttonContainer.GetChild(0) is Control first)
        {
            first.TryGrabFocus();
        }
    }

    private static async Task ShowRoomsAsync(NJoinFriendScreen screen)
    {
        Control buttonContainer = screen.GetNode<Control>("%ButtonContainer");
        Control indicator = screen.GetNode<Control>("%LoadingIndicator");
        MegaLabel noRooms = screen.GetNode<MegaLabel>("%NoFriendsText");
        indicator.Visible = true;
        noRooms.Visible = false;
        ClearButtons(buttonContainer);

        IReadOnlyList<RelayRoomInfo> rooms;
        string emptyText = "当前服务器没有可加入房间";
        try
        {
            rooms = await RelayApi.ListRoomsAsync(
                RelayConfig.ServerHost,
                RelayConfig.ServerPort,
                CancellationToken.None);
            rooms = RelayRoomCatalog.Replace(rooms);
        }
        catch (Exception error)
        {
            RelayLog.Warn($"读取中转房间失败: {error.Message}");
            rooms = Array.Empty<RelayRoomInfo>();
            emptyText = $"无法连接联机优化服务器\n{RelayApi.DescribeConnectionError(error, RelayConfig.ServerHost, RelayConfig.ServerPort)}";
        }

        if (!GodotObject.IsInstanceValid(screen) || !screen.IsInsideTree())
        {
            return;
        }

        ReconnectTicket? ticket = ReconnectTicketStore.Load();
        if (ticket != null)
        {
            NJoinFriendButton reconnect = NJoinFriendButton.Create(1);
            buttonContainer.AddChild(reconnect);
            RelayNameDirectory.Register(1, "检测到中断的对局, 一键重连");
            reconnect.Connect(
                NClickableControl.SignalName.Released,
                Callable.From<NButton>(_ => BeginTicketReconnect(screen, ticket)));
        }

        foreach (RelayRoomInfo room in rooms)
        {
            if (!RelayRoomCatalog.TryGetDisplayId(room.RoomId, out ulong displayId))
            {
                continue;
            }

            NJoinFriendButton button = NJoinFriendButton.Create(displayId);
            buttonContainer.AddChild(button);
            button.Connect(
                NClickableControl.SignalName.Released,
                Callable.From<NButton>(_ => BeginJoin(screen, room)));
        }

        FinishList(
            indicator,
            noRooms,
            buttonContainer,
            rooms.Count == 0 ? emptyText : "房间列表无法显示");
    }

    private static void BeginTicketReconnect(NJoinFriendScreen screen, ReconnectTicket ticket)
    {
        RelayRoomInfo room = new(
            ticket.RoomId,
            ticket.Nickname + "的房间",
            ticket.Nickname,
            1,
            4,
            true,
            Array.Empty<RelayPlayerInfo>(),
            Array.Empty<RelaySavedSlot>());
        BeginJoin(screen, room);
    }

    private static void BeginJoin(NJoinFriendScreen screen, RelayRoomInfo room)
    {
        if (Interlocked.CompareExchange(ref _joinInProgress, 1, 0) != 0)
        {
            return;
        }
        _ = JoinAsync(screen, room);
    }

    private static async Task JoinAsync(NJoinFriendScreen screen, RelayRoomInfo room)
    {
        try
        {
            RefreshNames(room.Players);
            ulong? selectedNetId = ResolveJoinNetId(room);
            if (!selectedNetId.HasValue)
            {
                return;
            }
            ulong netId = selectedNetId.Value;
            RelayNameDirectory.Register(netId, RelayConfig.EffectiveNickname);
            RelayClientInitializer initializer = new(
                room,
                netId,
                RelayConfig.EffectiveNickname);
            await screen.JoinGameAsync(initializer);
        }
        catch (Exception error)
        {
            RelayLog.Error($"加入中转房间失败：{error}");
        }
        finally
        {
            Interlocked.Exchange(ref _joinInProgress, 0);
        }
    }

    private static ulong? ResolveJoinNetId(RelayRoomInfo room)
    {
        if (room.SavedSlots.Count == 0)
        {
            return RelayConfig.GetOrCreateClientNetId();
        }

        IReadOnlyList<RelaySavedSlot> candidates = room.SavedSlots
            .Where(slot => !slot.IsHost)
            .ToList();
        if (candidates.Count == 0)
        {
            RelayUi.ShowMessage("无法接替存档", "该多人存档只有房主槽位，没有可供加入的玩家槽位。");
            return null;
        }

        HashSet<string> acceptedNames = new(StringComparer.OrdinalIgnoreCase)
        {
            RelayConfig.EffectiveNickname
        };
        try
        {
            if (MegaCrit.Sts2.Core.Platform.Steam.SteamInitializer.Initialized)
            {
                string steamName = MegaCrit.Sts2.Core.Platform.PlatformUtil.GetPlayerNameRaw(
                    MegaCrit.Sts2.Core.Platform.PlatformType.Steam,
                    MegaCrit.Sts2.Core.Platform.PlatformUtil.GetLocalPlayerId(
                        MegaCrit.Sts2.Core.Platform.PlatformType.Steam));
                steamName = RelayConfig.SanitizeNickname(steamName);
                if (!string.IsNullOrWhiteSpace(steamName))
                {
                    acceptedNames.Add(steamName);
                }
            }
        }
        catch
        {
        }

        ulong steamId = 0;
        try
        {
            if (MegaCrit.Sts2.Core.Platform.Steam.SteamInitializer.Initialized)
            {
                steamId = MegaCrit.Sts2.Core.Platform.PlatformUtil.GetLocalPlayerId(
                    MegaCrit.Sts2.Core.Platform.PlatformType.Steam);
            }
        }
        catch
        {
        }

        SlotMatch match = SlotResolver.Resolve(
            candidates.Select(slot => new SlotCandidate(slot.NetId, slot.Name, slot.Character, slot.IsHost, slot.SteamId, slot.DeviceId)).ToList(),
            steamId,
            RelayConfig.GetOrCreateClientNetId(),
            acceptedNames);
        if (match.Kind is SlotMatchKind.SteamId or SlotMatchKind.DeviceId or SlotMatchKind.UniqueName)
        {
            return match.NetId;
        }

        if (match.Kind == SlotMatchKind.AmbiguousName)
        {
            RelayUi.ShowMessage(
                "同名玩家冲突",
                $"存档中有 {match.Options.Count} 个玩家昵称冲突. 请改用不重复昵称后再加入.");
            return null;
        }

        string available = string.Join(
            "\n",
            candidates.Select(slot => $"· {slot.Name} ({slot.Character})"));
        RelayUi.ShowMessage(
            "请认领存档槽位",
            $"当前身份没有唯一匹配的存档槽位. 可选玩家:\n{available}\n请把昵称改成要认领的角色名后再加入.");
        return match.Options.Count == 1 ? match.Options[0].NetId : null;
    }

    private static void RefreshNames(IEnumerable<RelayPlayerInfo> players)
    {
        foreach (RelayPlayerInfo player in players)
        {
            RelayNameDirectory.Register(player.NetId, player.Name);
        }
    }

    private static void SetTitle(Node screen, string text)
    {
        if (screen.GetNodeOrNull<MegaLabel>("TitleLabel") is { } title)
        {
            title.SetTextAutoSize(text);
        }
    }
}

