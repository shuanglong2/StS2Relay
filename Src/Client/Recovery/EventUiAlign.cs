using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace StS2Relay.Client;

internal static class EventUiAlign
{
    public static void RefreshIfMissing()
    {
        if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
        {
            return;
        }

        try
        {
            NEventRoom? room = NEventRoom.Instance;
            if (room?.Layout == null || NRun.Instance == null)
            {
                return;
            }

            EventModel localEvent = RunManager.Instance.EventSynchronizer.GetLocalEvent();
            if (localEvent == null || localEvent.IsFinished || localEvent.CurrentOptions.Count == 0)
            {
                return;
            }

            bool hasVisible = room.Layout.OptionButtons.Any(button =>
                button.Visible && button.Option != null && !button.Option.IsLocked);
            if (hasVisible)
            {
                return;
            }

            room.SetOptions(localEvent);
            RelayLog.Info($"已补全事件选项界面: {localEvent.Id.Entry}.");
        }
        catch (Exception error)
        {
            RelayLog.Warn($"补全事件选项界面失败: {error.Message}");
        }
    }

    public static bool TryChooseLocalOption(int index)
    {
        try
        {
            RefreshIfMissing();
            EventModel localEvent = RunManager.Instance.EventSynchronizer.GetLocalEvent();
            if (localEvent == null || localEvent.IsFinished || localEvent.CurrentOptions.Count == 0)
            {
                return false;
            }

            int clamped = Math.Clamp(index, 0, localEvent.CurrentOptions.Count - 1);
            if (localEvent.CurrentOptions[clamped].IsLocked)
            {
                return false;
            }

            NEventRoom? room = NEventRoom.Instance;
            List<NEventOptionButton> buttons = room?.Layout?.OptionButtons
                .Where(button => button.Visible && button.Option != null && !button.Option.IsLocked)
                .ToList() ?? new List<NEventOptionButton>();
            if (buttons.Count > 0)
            {
                buttons[Math.Clamp(index, 0, buttons.Count - 1)].ForceClick();
                return true;
            }

            RunManager.Instance.EventSynchronizer.ChooseLocalOption(clamped);
            RelayLog.Info($"事件界面未就绪, 已直接选择选项 {clamped}.");
            return true;
        }
        catch (Exception error)
        {
            RelayLog.Warn($"选择事件选项失败: {error.Message}");
            return false;
        }
    }
}
