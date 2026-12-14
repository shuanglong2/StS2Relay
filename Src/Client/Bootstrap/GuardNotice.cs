using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;

namespace StS2Relay.Client;

internal static class GuardNotice
{
    private static bool _shown;

    [HarmonyPatch(typeof(NMainMenu), "_Ready")]
    private static class MainMenuReadyPatch
    {
        private static void Postfix(NMainMenu __instance)
        {
            BaseLibOptional.TryInstall();
            if (ModGuard.AllowsGameplay || _shown)
            {
                return;
            }

            NGame? game = NGame.Instance;
            if (game == null || !GodotObject.IsInstanceValid(game))
            {
                return;
            }

            if (game.FindChild("Sts2RelayGuardNotice", recursive: true, owned: false) != null)
            {
                return;
            }

            _shown = true;
            CanvasLayer layer = new()
            {
                Name = "Sts2RelayGuardNotice",
                Layer = 1200
            };
            ColorRect shade = new()
            {
                Color = new Color(0f, 0f, 0f, 0.72f),
                MouseFilter = Control.MouseFilterEnum.Stop
            };
            shade.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            layer.AddChild(shade);

            CenterContainer center = new();
            center.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            layer.AddChild(center);

            PanelContainer panel = new()
            {
                CustomMinimumSize = new Vector2(640, 0)
            };
            center.AddChild(panel);

            MarginContainer margin = new();
            margin.AddThemeConstantOverride("margin_left", 24);
            margin.AddThemeConstantOverride("margin_right", 24);
            margin.AddThemeConstantOverride("margin_top", 20);
            margin.AddThemeConstantOverride("margin_bottom", 20);
            panel.AddChild(margin);

            VBoxContainer body = new();
            body.AddThemeConstantOverride("separation", 12);
            margin.AddChild(body);
            body.AddChild(new Label
            {
                Text = "StS2Relay 已停用",
                HorizontalAlignment = HorizontalAlignment.Center
            });
            body.AddChild(new Label
            {
                Text = ModGuard.Reason,
                AutowrapMode = TextServer.AutowrapMode.WordSmart
            });
            Button close = new()
            {
                Text = "知道了",
                CustomMinimumSize = new Vector2(140, 40)
            };
            close.Connect(BaseButton.SignalName.Pressed, Callable.From(() => layer.QueueFree()));
            body.AddChild(close);
            game.AddChild(layer);
            _ = __instance;
        }
    }
}
