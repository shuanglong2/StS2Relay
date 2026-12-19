using Godot;
using MegaCrit.Sts2.Core.Nodes;

namespace StS2Relay.Client;

internal static class ReconnectOverlay
{
    private static CanvasLayer? _layer;
    private static Label? _label;

    public static void Show(string text)
    {
        try
        {
            Callable.From(() => ShowNow(text)).CallDeferred();
        }
        catch
        {
        }
    }

    public static void Hide()
    {
        try
        {
            Callable.From(HideNow).CallDeferred();
        }
        catch
        {
        }
    }

    private static void ShowNow(string text)
    {
        NGame? game = NGame.Instance;
        if (game == null || !GodotObject.IsInstanceValid(game))
        {
            return;
        }

        if (_layer == null || !GodotObject.IsInstanceValid(_layer))
        {
            _layer = new CanvasLayer { Name = "Sts2RelayReconnectOverlay", Layer = 1100 };
            ColorRect shade = new()
            {
                Color = new Color(0f, 0f, 0f, 0.45f),
                MouseFilter = Control.MouseFilterEnum.Ignore
            };
            shade.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            _layer.AddChild(shade);
            _label = new Label
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            _label.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            _layer.AddChild(_label);
            game.AddChild(_layer);
        }

        if (_label != null)
        {
            _label.Text = text;
        }
    }

    private static void HideNow()
    {
        if (_layer != null && GodotObject.IsInstanceValid(_layer))
        {
            _layer.QueueFree();
        }

        _layer = null;
        _label = null;
    }
}
