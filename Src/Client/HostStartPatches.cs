using System;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Screens.Blitz;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.CustomRun;
using MegaCrit.Sts2.Core.Nodes.Screens.DailyRun;
using MegaCrit.Sts2.Core.Nodes.Screens.Dread;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Platform.Steam;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace StS2Relay.Client;

/// <summary>
/// 原版 ENet 主机启动会丢弃 StartENetHost 的返回值. 失败后仍读取 NetId, 界面只显示内部错误.
/// </summary>
internal static class HostStartPatches
{
    [HarmonyPatch(typeof(NMultiplayerHostSubmenu), nameof(NMultiplayerHostSubmenu.StartHostAsync))]
    private static class HostSubmenuStartPatch
    {
        private static bool Prefix(
            GameMode gameMode,
            bool isCustom,
            Control loadingOverlay,
            NSubmenuStack stack,
            ref Task __result)
        {
            if (!ShouldReplaceHost())
            {
                return true;
            }

            __result = StartHostAsync(gameMode, isCustom, loadingOverlay, stack);
            return false;
        }
    }

    [HarmonyPatch(typeof(NMultiplayerSubmenu), "StartHostAsync")]
    private static class MultiplayerSubmenuStartPatch
    {
        private static bool Prefix(
            ref SerializableRun run,
            Control ____loadingOverlay,
            NSubmenuStack ____stack,
            ref Task __result)
        {
            if (!ShouldReplaceHost())
            {
                return true;
            }

            RelaySaveSlots.PrepareHostSave(ref run);
            __result = StartLoadHostAsync(run, ____loadingOverlay, ____stack);
            return false;
        }
    }

    private static bool ShouldReplaceHost() =>
        ModGuard.AllowsGameplay &&
        RelayConfig.Enabled &&
        RelayConfig.Mode != LinkMode.Steam &&
        (RelayConfig.Mode != LinkMode.Relay || RelayConfig.IsUsable);

    private static async Task StartHostAsync(
        GameMode gameMode,
        bool isCustom,
        Control loadingOverlay,
        NSubmenuStack stack)
    {
        PlatformType platformType =
            SteamInitializer.Initialized && !CommandLineHelper.HasArg("fastmp")
                ? PlatformType.Steam
                : PlatformType.None;
        loadingOverlay.Visible = true;
        try
        {
            NetHostGameService netService = new(PeerVersionInfo.LocalDefault());
            NetErrorInfo? netErrorInfo = null;
            if (platformType == PlatformType.Steam)
            {
                netErrorInfo = await netService.StartSteamHost(4);
            }
            else
            {
                netErrorInfo = netService.StartENetHost(33771, 4);
            }

            if (!netErrorInfo.HasValue)
            {
                if (isCustom)
                {
                    NCustomRunScreen customScreen = stack.GetSubmenuType<NCustomRunScreen>();
                    customScreen.InitializeMultiplayerAsHost(netService, 4);
                    stack.Push(customScreen);
                    return;
                }

                switch (gameMode)
                {
                    case GameMode.Standard:
                        {
                            NCharacterSelectScreen screen = stack.GetSubmenuType<NCharacterSelectScreen>();
                            screen.InitializeMultiplayerAsHost(netService, 4);
                            stack.Push(screen);
                            break;
                        }
                    case GameMode.Daily:
                        {
                            NDailyRunScreen screen = stack.GetSubmenuType<NDailyRunScreen>();
                            screen.InitializeMultiplayerAsHost(netService);
                            stack.Push(screen);
                            break;
                        }
                    case GameMode.Blitz:
                        {
                            NBlitzScreen screen = stack.GetSubmenuType<NBlitzScreen>();
                            screen.InitializeMultiplayerAsHost(netService, 4);
                            stack.Push(screen);
                            break;
                        }
                    case GameMode.Dread:
                        {
                            NDreadScreen screen = stack.GetSubmenuType<NDreadScreen>();
                            screen.InitializeMultiplayerAsHost(netService, 4);
                            stack.Push(screen);
                            break;
                        }
                    default:
                        throw new InvalidOperationException();
                }
            }
            else
            {
                NErrorPopup? popup = NErrorPopup.Create(netErrorInfo.Value);
                if (popup != null)
                {
                    NModalContainer.Instance?.Add(popup);
                }
            }
        }
        catch (Exception exception)
        {
            RelayLog.Error("主机启动失败: " + exception);
            NErrorPopup? popup = NErrorPopup.Create(new NetErrorInfo(NetError.InternalError, selfInitiated: false));
            if (popup != null)
            {
                NModalContainer.Instance?.Add(popup);
            }

            throw;
        }
        finally
        {
            loadingOverlay.Visible = false;
        }
    }

    private static async Task StartLoadHostAsync(
        SerializableRun run,
        Control loadingOverlay,
        NSubmenuStack stack)
    {
        PlatformType platformType =
            SteamInitializer.Initialized && !CommandLineHelper.HasArg("fastmp")
                ? PlatformType.Steam
                : PlatformType.None;
        loadingOverlay.Visible = true;
        try
        {
            NetHostGameService netService = new(PeerVersionInfo.LocalDefault());
            NetErrorInfo? netErrorInfo = null;
            if (platformType == PlatformType.Steam)
            {
                netErrorInfo = await netService.StartSteamHost(4);
            }
            else
            {
                netErrorInfo = netService.StartENetHost(33771, 4);
            }

            if (!netErrorInfo.HasValue)
            {
                if (run.GameMode == GameMode.Daily)
                {
                    NDailyRunLoadScreen screen = stack.GetSubmenuType<NDailyRunLoadScreen>();
                    screen.InitializeAsHost(netService, run);
                    stack.Push(screen);
                }
                else if (run.IsCustomGame)
                {
                    NCustomRunLoadScreen screen = stack.GetSubmenuType<NCustomRunLoadScreen>();
                    screen.InitializeAsHost(netService, run);
                    stack.Push(screen);
                }
                else
                {
                    NMultiplayerLoadGameScreen screen = stack.GetSubmenuType<NMultiplayerLoadGameScreen>();
                    screen.InitializeAsHost(netService, run);
                    stack.Push(screen);
                }
            }
            else
            {
                NErrorPopup? popup = NErrorPopup.Create(netErrorInfo.Value);
                if (popup != null)
                {
                    NModalContainer.Instance?.Add(popup);
                }
            }
        }
        finally
        {
            loadingOverlay.Visible = false;
        }
    }
}
