using System.Reflection;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;

namespace StS2Relay.Client;

internal enum GuardState
{
    Ready,
    DisabledByConflict,
    DisabledBySymbols
}

internal static class ModGuard
{
    public const string SupportedGameVersion = "0.115.0";

    private static readonly string[] ConflictMarkers =
    [
        "DirectConnectIP",
        "STS2HostCardAuthority",
        "AutoReconnectMinCore"
    ];

    public static GuardState State { get; private set; } = GuardState.Ready;

    public static string Reason { get; private set; } = string.Empty;

    public static IReadOnlyList<string> Conflicts { get; private set; } = Array.Empty<string>();

    public static bool AllowsGameplay => State == GuardState.Ready;

    public static void Evaluate()
    {
        try
        {
            List<string> conflicts = FindConflicts();
            if (conflicts.Count > 0)
            {
                Conflicts = conflicts;
                State = GuardState.DisabledByConflict;
                Reason = "检测到冲突模组: " + string.Join(", ", conflicts) +
                    ". StS2Relay 已停用联机补丁, 卸下这些模组后重启游戏.";
                return;
            }

            if (!CoreSymbolsExist(out string missing))
            {
                State = GuardState.DisabledBySymbols;
                Reason = "当前游戏缺少联机入口 " + missing +
                    ". StS2Relay 已停用, 请确认游戏版本为 " + SupportedGameVersion + ".";
                return;
            }

            State = GuardState.Ready;
            Reason = string.Empty;
        }
        catch (Exception error)
        {
            State = GuardState.DisabledBySymbols;
            Reason = "启动自检失败, StS2Relay 已停用: " + error.Message;
        }
    }

    private static bool CoreSymbolsExist(out string missing)
    {
        if (typeof(NetHostGameService).GetMethod(nameof(NetHostGameService.StartSteamHost)) == null)
        {
            missing = "NetHostGameService.StartSteamHost";
            return false;
        }

        if (typeof(NetHostGameService).GetMethod(nameof(NetHostGameService.StartENetHost)) == null)
        {
            missing = "NetHostGameService.StartENetHost";
            return false;
        }

        if (typeof(NMainMenu).GetMethod(
                "_Ready",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) == null)
        {
            missing = "NMainMenu._Ready";
            return false;
        }

        missing = string.Empty;
        return true;
    }

    private static List<string> FindConflicts()
    {
        HashSet<string> found = new(StringComparer.OrdinalIgnoreCase);
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            string name = assembly.GetName().Name ?? string.Empty;
            if (IsConflict(name))
            {
                found.Add(name);
            }
        }

        return found.OrderBy(item => item, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsConflict(string name)
    {
        if (name.Length == 0 ||
            name.Contains("StS2Relay", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("sts2relay", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("BaseLib", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("RitsuLib", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (name.StartsWith("AutoReconnect", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (string marker in ConflictMarkers)
        {
            if (name.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
