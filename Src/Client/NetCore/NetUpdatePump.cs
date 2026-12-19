using Godot;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;

namespace StS2Relay.Client;

internal static class NetUpdatePump
{
    private static Godot.Timer? _timer;

    public static void Ensure()
    {
        try
        {
            NGame? game = NGame.Instance;
            if (game == null || !GodotObject.IsInstanceValid(game))
            {
                return;
            }

            if (_timer != null && GodotObject.IsInstanceValid(_timer))
            {
                return;
            }

            _timer = new Godot.Timer
            {
                Name = "Sts2RelayNetUpdatePump",
                WaitTime = 0.05,
                Autostart = true,
                ProcessMode = Node.ProcessModeEnum.Always
            };
            _timer.Connect(Godot.Timer.SignalName.Timeout, Callable.From(Pump));
            game.AddChild(_timer);
            _timer.Start();
        }
        catch
        {
        }
    }

    public static async Task<T> PumpUntilAsync<T>(INetGameService service, Func<Task<T>> action)
    {
        Task<T> task = action();
        SceneTree? tree = Engine.GetMainLoop() as SceneTree;
        while (!task.IsCompleted)
        {
            try
            {
                service.Update();
            }
            catch (Exception error)
            {
                RelayLog.Warn($"重连期间网络更新失败: {error.Message}");
            }

            if (tree != null)
            {
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }
            else
            {
                await Task.Delay(16);
            }
        }

        try
        {
            service.Update();
        }
        catch
        {
        }

        return await task;
    }

    private static void Pump()
    {
        try
        {
            CombatSeatRetainer.Tick();
            if (SessionCoordinator.IsHolding)
            {
                RunManager.Instance.NetService?.Update();
            }
        }
        catch
        {
        }
    }
}
