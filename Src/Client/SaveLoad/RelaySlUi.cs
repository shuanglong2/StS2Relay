using Godot;
using HarmonyLib;
using MegaCrit.Sts2.addons.mega_text;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.Capstones;
using MegaCrit.Sts2.Core.Nodes.Screens.PauseMenu;
using MegaCrit.Sts2.Core.Runs;

namespace StS2Relay.Client;

internal static partial class RelaySlUi
{
    private const string ButtonName = "Sts2RelaySlButton";
    private const string ConfirmLayerName = "Sts2RelaySlConfirmLayer";

    private static TaskCompletionSource<bool>? _confirm;
    private static int _confirmGeneration;

    public static async Task<bool> ConfirmAsync(string title, string body)
    {
        int generation = Interlocked.Increment(ref _confirmGeneration);
        TaskCompletionSource<bool> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _confirm = done;
        Callable.From(() => ShowConfirmNow(generation, title, body, done)).CallDeferred();
        return await done.Task;
    }

    public static void DismissConfirm(bool approved)
    {
        Interlocked.Increment(ref _confirmGeneration);
        TaskCompletionSource<bool>? pending = _confirm;
        _confirm = null;
        pending?.TrySetResult(approved);
        Callable.From(CloseConfirmLayer).CallDeferred();
    }

    private static void CloseConfirmLayer()
    {
        try
        {
            if (NGame.Instance?.FindChild(ConfirmLayerName, recursive: true, owned: false) is { } existing &&
                GodotObject.IsInstanceValid(existing))
            {
                existing.QueueFree();
            }
        }
        catch
        {
        }
    }

    public static void ShowMessage(string title, string body) => RelayUi.ShowMessage(title, body);

    private static bool CanShowMultiplayerSl() =>
        ModGuard.AllowsGameplay &&
        RelayConfig.Enabled &&
        RunManager.Instance.IsInProgress &&
        RunManager.Instance.State is { IsGameOver: false } &&
        RunManager.Instance.NetService?.Type is NetGameType.Host or NetGameType.Client;

    private static void ShowConfirmNow(int generation, string title, string body, TaskCompletionSource<bool> done)
    {
        try
        {
            if (generation != Volatile.Read(ref _confirmGeneration) || done.Task.IsCompleted)
            {
                done.TrySetResult(false);
                return;
            }

            NGame? game = NGame.Instance;
            if (game == null || !GodotObject.IsInstanceValid(game))
            {
                done.TrySetResult(false);
                return;
            }

            if (game.FindChild(ConfirmLayerName, recursive: true, owned: false) is { } existing)
            {
                existing.QueueFree();
            }

            RelaySlConfirmLayer layer = new(title, body, done)
            {
                Name = ConfirmLayerName,
                Layer = 1250,
                ProcessMode = Node.ProcessModeEnum.Always
            };
            game.AddChild(layer);
        }
        catch (Exception error)
        {
            RelayLog.Warn($"显示 SL 确认框失败: {error.Message}");
            done.TrySetResult(false);
        }
    }

    [HarmonyPatch(typeof(NPauseMenu), "_Ready")]
    private static class PauseMenuPatch
    {
        private static void Postfix(NPauseMenu __instance)
        {
            if (!CanShowMultiplayerSl())
            {
                return;
            }

            Control? container = __instance.GetNodeOrNull<Control>("%ButtonContainer");
            if (container == null || container.GetNodeOrNull(ButtonName) != null)
            {
                return;
            }

            NPauseMenuButton? template = container.GetNodeOrNull<NPauseMenuButton>("SaveAndQuit")
                ?? container.GetNodeOrNull<NPauseMenuButton>("Disconnect");
            if (template == null)
            {
                return;
            }

            NPauseMenuButton button = (NPauseMenuButton)template.Duplicate((int)Node.DuplicateFlags.UseInstantiation);
            button.Name = ButtonName;
            button.Visible = true;
            if (button.GetNodeOrNull<TextureRect>("ButtonImage") is { Material: ShaderMaterial shader })
            {
                button.GetNode<TextureRect>("ButtonImage").Material = (ShaderMaterial)shader.Duplicate();
            }

            container.AddChild(button);
            MegaLabel? label = button.GetNodeOrNull<MegaLabel>("Label");
            label?.SetTextAutoSize("S & L");
            button.Connect(
                NClickableControl.SignalName.Released,
                Callable.From<NButton>(_ =>
                {
                    try
                    {
                        NCapstoneContainer.Instance?.Close();
                    }
                    catch
                    {
                    }

                    RelaySlCoordinator.RequestManualSl();
                }));

            RebuildFocusChain(container);
        }

        private static void RebuildFocusChain(Control container)
        {
            List<Control> visibleButtons = container.GetChildren()
                .OfType<Control>()
                .Where(control => control.Visible && control.FocusMode != Control.FocusModeEnum.None)
                .ToList();
            if (visibleButtons.Count == 0)
            {
                return;
            }

            for (int i = 0; i < visibleButtons.Count; i++)
            {
                NodePath self = visibleButtons[i].GetPath();
                visibleButtons[i].FocusNeighborLeft = self;
                visibleButtons[i].FocusNeighborRight = self;
                visibleButtons[i].FocusNeighborTop = visibleButtons[i > 0 ? i - 1 : ^1].GetPath();
                visibleButtons[i].FocusNeighborBottom = visibleButtons[i < visibleButtons.Count - 1 ? i + 1 : 0].GetPath();
            }
        }
    }

    [HarmonyPatch(typeof(NRun), nameof(NRun._Ready))]
    private static class HotkeyPatch
    {
        private static void Postfix(NRun __instance)
        {
            if (__instance.GetNodeOrNull("Sts2RelaySlHotkey") != null)
            {
                return;
            }

            __instance.AddChild(new RelaySlHotkeyNode { Name = "Sts2RelaySlHotkey" });
        }
    }

    private partial class RelaySlHotkeyNode : Node
    {
        public override void _UnhandledInput(InputEvent @event)
        {
            if (!CanShowMultiplayerSl() || RelaySlReloader.IsReloading || ReloadGuards.IsReloading)
            {
                return;
            }

            if (@event is InputEventKey { Pressed: true, Echo: false, Keycode: Key.F5 })
            {
                RelaySlCoordinator.RequestManualSl();
                GetViewport().SetInputAsHandled();
            }
        }
    }

    private sealed partial class RelaySlConfirmLayer : CanvasLayer
    {
        private readonly TaskCompletionSource<bool> _done;

        public RelaySlConfirmLayer(string title, string body, TaskCompletionSource<bool> done)
        {
            _done = done;

            ColorRect shade = new()
            {
                Color = new Color(0f, 0f, 0f, 0.72f),
                MouseFilter = Control.MouseFilterEnum.Stop
            };
            shade.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            AddChild(shade);

            CenterContainer center = new();
            center.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            AddChild(center);

            PanelContainer panel = new()
            {
                CustomMinimumSize = new Vector2(540, 0)
            };
            center.AddChild(panel);

            MarginContainer margin = new();
            margin.AddThemeConstantOverride("margin_left", 28);
            margin.AddThemeConstantOverride("margin_right", 28);
            margin.AddThemeConstantOverride("margin_top", 24);
            margin.AddThemeConstantOverride("margin_bottom", 24);
            panel.AddChild(margin);

            VBoxContainer vbox = new();
            vbox.AddThemeConstantOverride("separation", 16);
            margin.AddChild(vbox);

            Label titleLabel = new()
            {
                Text = title,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            titleLabel.AddThemeFontSizeOverride("font_size", 24);
            vbox.AddChild(titleLabel);

            Label bodyLabel = new()
            {
                Text = body,
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            bodyLabel.AddThemeFontSizeOverride("font_size", 18);
            vbox.AddChild(bodyLabel);

            HBoxContainer buttons = new()
            {
                Alignment = BoxContainer.AlignmentMode.Center
            };
            buttons.AddThemeConstantOverride("separation", 20);
            vbox.AddChild(buttons);

            Button cancel = new()
            {
                Text = "取消",
                CustomMinimumSize = new Vector2(130, 42)
            };
            cancel.Connect(BaseButton.SignalName.Pressed, Callable.From(() => Resolve(false)));
            buttons.AddChild(cancel);

            Button confirm = new()
            {
                Text = "确定",
                CustomMinimumSize = new Vector2(130, 42)
            };
            confirm.Connect(BaseButton.SignalName.Pressed, Callable.From(() => Resolve(true)));
            buttons.AddChild(confirm);
        }

        public override void _UnhandledInput(InputEvent @event)
        {
            if (@event is InputEventKey { Pressed: true, Echo: false, Keycode: Key.Escape })
            {
                Resolve(false);
                GetViewport().SetInputAsHandled();
            }
        }

        public override void _ExitTree()
        {
            _done.TrySetResult(false);
        }

        private void Resolve(bool approved)
        {
            _done.TrySetResult(approved);
            QueueFree();
        }
    }
}
