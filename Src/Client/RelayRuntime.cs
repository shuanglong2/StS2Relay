using Godot;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;

namespace StS2Relay.Client;

internal static class RelayNetworkPause
{
    private static readonly object Sync = new();
    private static Godot.Timer? _timer;
    private static bool _paused;
    private static bool _treeWasPaused;
    private static bool _relayOwnsPause;
    private static string _reason = string.Empty;
    private static int _remainingSeconds;
    private static Label? _detail;

    public static void Set(bool paused, string reason = "", int remainingSeconds = 0)
    {
        SessionCoordinator.SetTransportPaused(paused);
        lock (Sync)
        {
            _paused = paused;
            _reason = reason;
            _remainingSeconds = Math.Max(0, remainingSeconds);
        }

        ScheduleApply();
    }

    public static void Reset()
    {
        Set(false);
    }

    private static void ScheduleApply()
    {
        try
        {
            Callable.From(Apply).CallDeferred();
        }
        catch
        {
        }
    }

    private static void Apply()
    {
        NGame? game = NGame.Instance;
        if (game == null || !GodotObject.IsInstanceValid(game))
        {
            return;
        }

        EnsureTimer(game);
        bool paused;
        string reason;
        int remaining;
        lock (Sync)
        {
            paused = _paused;
            reason = _reason;
            remaining = _remainingSeconds;
        }

        SceneTree? tree = game.GetTree();
        if (tree == null)
        {
            return;
        }

        EnsureDetail(game);
        if (paused)
        {
            if (!_relayOwnsPause)
            {
                _treeWasPaused = tree.Paused;
                _relayOwnsPause = true;
            }

            game.TimeoutOverlay.ProcessMode = Node.ProcessModeEnum.Always;
            game.TimeoutOverlay.Visible = true;
            tree.Paused = true;
            if (_detail != null)
            {
                string channel = RelayConfig.Mode switch
                {
                    LinkMode.Lan => "局域网",
                    LinkMode.Direct => "直连 IP",
                    LinkMode.Steam => "Steam",
                    _ => "中继"
                };
                _detail.Text = string.IsNullOrWhiteSpace(reason)
                    ? $"连接中断, 通道 {channel}, 剩余 {remaining} 秒"
                    : $"{reason}  通道 {channel}, 剩余 {remaining} 秒";
                _detail.Visible = true;
            }
        }
        else if (_relayOwnsPause)
        {
            game.TimeoutOverlay.Visible = false;
            tree.Paused = _treeWasPaused;
            _treeWasPaused = false;
            _relayOwnsPause = false;
            if (_detail != null)
            {
                _detail.Visible = false;
            }
        }
    }

    private static void EnsureTimer(NGame game)
    {
        if (_timer != null && GodotObject.IsInstanceValid(_timer))
        {
            return;
        }

        _timer = new Godot.Timer
        {
            Name = "Sts2RelayOptimizerPauseTimer",
            WaitTime = 0.2,
            Autostart = true,
            ProcessMode = Node.ProcessModeEnum.Always
        };
        _timer.Connect(Godot.Timer.SignalName.Timeout, Callable.From(Apply));
        game.AddChild(_timer);
        _timer.Start();
    }

    private static void EnsureDetail(NGame game)
    {
        if (_detail != null && GodotObject.IsInstanceValid(_detail))
        {
            return;
        }

        _detail = new Label
        {
            Name = "Sts2RelayPauseDetail",
            HorizontalAlignment = HorizontalAlignment.Center,
            ProcessMode = Node.ProcessModeEnum.Always
        };
        _detail.SetAnchorsPreset(Control.LayoutPreset.CenterBottom);
        _detail.OffsetTop = -80;
        _detail.OffsetBottom = -40;
        game.TimeoutOverlay.AddChild(_detail);
    }
}

internal static class RelayUi
{
    public static void ShowRoomCode(string roomCode, string channel)
    {
        if (string.IsNullOrWhiteSpace(roomCode))
        {
            return;
        }

        ShowMessage("中继房间码", $"房间码 {roomCode}, 当前通道 {channel}. 可把房间码发给队友加入.");
    }

    public static void ShowMessage(string title, string message)
    {
        try
        {
            Callable.From(() =>
            {
                NErrorPopup? popup = NErrorPopup.Create(title, message, showReportBugButton: false);
                if (popup != null && NModalContainer.Instance != null)
                {
                    NModalContainer.Instance.Add(popup);
                }
            }).CallDeferred();
        }
        catch
        {
        }
    }

    public static void ShowNetworkError(string message)
    {
        RelayLog.Error(message);
        try
        {
            Callable.From(() =>
            {
                NErrorPopup? popup = NErrorPopup.Create(new NetErrorInfo(NetError.NoInternet, selfInitiated: false));
                if (popup != null && NModalContainer.Instance != null)
                {
                    NModalContainer.Instance.Add(popup);
                }
            }).CallDeferred();
        }
        catch
        {
        }
    }
}
