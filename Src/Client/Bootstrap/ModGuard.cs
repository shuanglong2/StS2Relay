using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Runs;
using StS2Relay.Common;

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

            string version = SafeGameVersion();
            if (!IsEditorOrDebugBuild() &&
                !string.IsNullOrWhiteSpace(version) &&
                !version.Contains(SupportedGameVersion, StringComparison.OrdinalIgnoreCase) &&
                !version.Contains("0.115.", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(version, "UNKNOWN", StringComparison.OrdinalIgnoreCase))
            {
                State = GuardState.DisabledBySymbols;
                Reason = "当前游戏版本 " + version + " 与模组支持的 " + SupportedGameVersion +
                    " 不一致. StS2Relay 已停用, 请等待模组更新.";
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
        (string Name, bool Ok)[] checks =
        [
            ("NetHostGameService.StartSteamHost", typeof(NetHostGameService).GetMethod(nameof(NetHostGameService.StartSteamHost)) != null),
            ("NetHostGameService.StartENetHost", typeof(NetHostGameService).GetMethod(nameof(NetHostGameService.StartENetHost)) != null),
            ("NetHost", typeof(NetHost).IsAbstract),
            ("NetClient", typeof(NetClient).IsAbstract),
            ("RunLobby", typeof(RunLobby).GetMethod("HandleClientRejoinRequestMessage", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public) != null),
            ("JoinFlow.Begin", typeof(JoinFlow).GetMethod(nameof(JoinFlow.Begin)) != null),
            ("ChecksumTracker.CompareChecksums", typeof(ChecksumTracker).GetMethod("CompareChecksums", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public) != null),
            ("CombatManager.Pause", typeof(CombatManager).GetMethod(nameof(CombatManager.Pause)) != null),
            ("CombatReplayWriter", typeof(CombatReplayWriter).GetField("_replay", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public) != null),
            ("RunManager.GetRejoinMessage", typeof(RunManager).GetMethod("GetRejoinMessage", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public) != null),
            ("NMainMenu._Ready", typeof(NMainMenu).GetMethod("_Ready", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) != null)
        ];

        foreach ((string name, bool ok) in checks)
        {
            if (!ok)
            {
                missing = name;
                return false;
            }
        }

        missing = string.Empty;
        return true;
    }

    private static List<string> FindConflicts()
    {
        HashSet<string> found = new(StringComparer.OrdinalIgnoreCase);
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly == typeof(ModGuard).Assembly)
            {
                continue;
            }

            string name = assembly.GetName().Name ?? string.Empty;
            if (ConflictRules.IsConflictName(name))
            {
                found.Add(name);
            }

            foreach (Type type in SafeGetTypes(assembly))
            {
                if (ConflictRules.IsConflictName(type.Name) || ConflictRules.IsConflictName(type.FullName))
                {
                    found.Add(type.Name);
                }
            }
        }

        try
        {
            foreach (Mod mod in ModManager.Mods)
            {
                string id = mod.manifest?.id ?? string.Empty;
                string name = mod.manifest?.name ?? string.Empty;
                if (ConflictRules.IsConflictName(id) || ConflictRules.IsConflictName(name))
                {
                    found.Add(string.IsNullOrWhiteSpace(name) ? id : name);
                }
            }
        }
        catch
        {
        }

        return found.OrderBy(item => item, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IEnumerable<Type> SafeGetTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException error)
        {
            return error.Types.Where(type => type != null)!;
        }
        catch
        {
            return Array.Empty<Type>();
        }
    }

    private static string SafeGameVersion()
    {
        try
        {
            return NGame.GetGameVersion();
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool IsEditorOrDebugBuild()
    {
        try
        {
            return OS.HasFeature("editor") || OS.IsDebugBuild();
        }
        catch
        {
            return false;
        }
    }
}
