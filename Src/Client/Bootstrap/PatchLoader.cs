using System.Reflection;
using HarmonyLib;

namespace StS2Relay.Client;

internal static class PatchLoader
{
    public static void ApplyAll(Harmony harmony)
    {
        IEnumerable<Type> types;
        try
        {
            types = typeof(Entry).Assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException error)
        {
            types = error.Types.Where(type => type != null)!;
        }

        foreach (Type type in types)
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
