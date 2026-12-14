using System.Reflection;
using HarmonyLib;

namespace StS2Relay.Client;

internal static class PatchLoader
{
    public static void ApplyAll(Harmony harmony)
    {
        foreach (Type type in typeof(Entry).Assembly.GetTypes())
        {
            if (type.GetCustomAttribute<HarmonyPatch>() == null)
            {
                continue;
            }

            Apply(harmony, type);
        }
    }

    public static void Apply(Harmony harmony, Type type)
    {
        try
        {
            harmony.CreateClassProcessor(type).Patch();
        }
        catch (Exception error)
        {
            RelayLog.Warn($"补丁 {type.Name} 未启用: {error.GetBaseException().Message}");
        }
    }
}
