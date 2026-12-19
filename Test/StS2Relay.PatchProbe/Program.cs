using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;

string dataDir = args.Length > 0
    ? args[0]
    : @"D:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64";
AppDomain.CurrentDomain.AssemblyResolve += (_, eventArgs) =>
{
    string name = new AssemblyName(eventArgs.Name).Name + ".dll";
    string candidate = Path.Combine(dataDir, name);
    return File.Exists(candidate) ? Assembly.LoadFrom(candidate) : null;
};
string clientDll = args.Length > 1
    ? args[1]
    : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "Publish", "client", "sts2relay", "sts2relay.dll"));

string[] required =
[
    Path.Combine(dataDir, "sts2.dll"),
    Path.Combine(dataDir, "0Harmony.dll")
];
foreach (string path in required)
{
    if (!File.Exists(path))
    {
        Console.Error.WriteLine("缺少程序集: " + path);
        return 1;
    }
}

(string Name, bool Ok)[] checks =
[
    ("NetHost", typeof(NetHost).IsAbstract),
    ("NetClient", typeof(NetClient).IsAbstract),
    ("StartSteamHost", typeof(NetHostGameService).GetMethod(nameof(NetHostGameService.StartSteamHost)) != null),
    ("StartENetHost", typeof(NetHostGameService).GetMethod(nameof(NetHostGameService.StartENetHost)) != null),
    ("JoinFlow.Begin", typeof(JoinFlow).GetMethod(nameof(JoinFlow.Begin)) != null),
    ("RunLobby rejoin", typeof(RunLobby).GetMethod("HandleClientRejoinRequestMessage", BindingFlags.Instance | BindingFlags.NonPublic) != null),
    ("RunLobby disconnect", typeof(RunLobby).GetMethod("OnDisconnectedFromClientAsHost", BindingFlags.Instance | BindingFlags.NonPublic) != null),
    ("CompareChecksums", typeof(ChecksumTracker).GetMethod("CompareChecksums", BindingFlags.Instance | BindingFlags.NonPublic) != null),
    ("StateDivergence", typeof(ChecksumTracker).GetMethod("OnReceivedStateDivergenceMessage", BindingFlags.Instance | BindingFlags.NonPublic) != null),
    ("CombatManager.Pause", typeof(CombatManager).GetMethod(nameof(CombatManager.Pause)) != null),
    ("CombatManager.Unpause", typeof(CombatManager).GetMethod(nameof(CombatManager.Unpause)) != null),
    ("CombatReplayWriter._replay", typeof(CombatReplayWriter).GetField("_replay", BindingFlags.Instance | BindingFlags.NonPublic) != null),
    ("NMainMenu._Ready", typeof(NMainMenu).GetMethod("_Ready", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) != null),
    ("NJoinFriendScreen.JoinGameAsync", typeof(NJoinFriendScreen).GetMethod(nameof(NJoinFriendScreen.JoinGameAsync)) != null),
    ("RunManager.LoadIntoLatestMapCoord", typeof(RunManager).GetMethod(nameof(RunManager.LoadIntoLatestMapCoord)) != null),
    ("RunManager._numReloads", typeof(RunManager).GetField("_numReloads", BindingFlags.Instance | BindingFlags.NonPublic) != null),
    ("RunManager.LocalPlayerDisconnected", typeof(RunManager).GetMethod(nameof(RunManager.LocalPlayerDisconnected)) != null),
    ("Cmd.WaitInternal", typeof(Cmd).GetMethod("WaitInternal", BindingFlags.Static | BindingFlags.NonPublic) != null),
    ("NPlayerHand.OnHolderUnfocused", typeof(NPlayerHand).GetMethod("OnHolderUnfocused", BindingFlags.Instance | BindingFlags.NonPublic) != null),
    ("PlayerChoiceSynchronizer.WaitForRemoteChoice", typeof(PlayerChoiceSynchronizer).GetMethod(nameof(PlayerChoiceSynchronizer.WaitForRemoteChoice)) != null),
    ("NetHostGameService._netHost", typeof(NetHostGameService).GetField("_netHost", BindingFlags.Instance | BindingFlags.NonPublic) != null)
];

int failed = 0;
foreach ((string name, bool ok) in checks)
{
    Console.WriteLine((ok ? "OK  " : "FAIL") + " " + name);
    if (!ok)
    {
        failed++;
    }
}

try
{
    Harmony harmony = new("sts2relay.patchprobe");
    MethodInfo pause = typeof(CombatManager).GetMethod(nameof(CombatManager.Pause))!;
    harmony.Patch(pause, prefix: new HarmonyMethod(typeof(ProbeHooks), nameof(ProbeHooks.Prefix)));
    Console.WriteLine("OK   Harmony Patch CombatManager.Pause");
    harmony.UnpatchAll("sts2relay.patchprobe");
}
catch (Exception error)
{
    Console.WriteLine("FAIL Harmony: " + error.Message);
    failed++;
}

if (File.Exists(clientDll))
{
    try
    {
        Assembly client = Assembly.LoadFrom(clientDll);
        Harmony harmony = new("sts2relay.patchprobe.client");
        int patched = 0;
        foreach (Type type in client.GetTypes())
        {
            if (type.GetCustomAttribute<HarmonyPatch>() == null)
            {
                continue;
            }

            try
            {
                harmony.CreateClassProcessor(type).Patch();
                patched++;
            }
            catch (Exception patchError)
            {
                Console.WriteLine($"FAIL 补丁 {type.FullName}: {patchError.GetBaseException().Message}");
                failed++;
            }
        }

        MethodInfo? leaveLobby = AccessTools.Method(typeof(Steamworks.SteamMatchmaking), nameof(Steamworks.SteamMatchmaking.LeaveLobby));
        MethodInfo? connectLobby = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Multiplayer.Transport.Steam.SteamClient), "ConnectToLobby");
        MethodInfo? isInLobby = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Multiplayer.Transport.Steam.SteamHost), "IsInLobby");
        if (leaveLobby == null || connectLobby == null || isInLobby == null)
        {
            Console.WriteLine("FAIL SteamLobbyRetention 目标方法缺失");
            failed++;
        }
        else
        {
            Console.WriteLine("OK   SteamLobbyRetention 目标方法齐全");
        }

        Console.WriteLine($"OK   客户端 Harmony 补丁 {patched} 个");
        harmony.UnpatchAll("sts2relay.patchprobe.client");
    }
    catch (Exception error)
    {
        Console.WriteLine("FAIL 客户端补丁: " + error.GetBaseException().Message);
        failed++;
    }
}
else
{
    Console.WriteLine("SKIP 未找到客户端 DLL: " + clientDll);
}

return failed == 0 ? 0 : 2;

internal static class ProbeHooks
{
    public static bool Prefix() => true;
}
