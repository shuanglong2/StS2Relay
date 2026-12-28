using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace StS2Relay.Client;

internal static class CombatCleanupAlign
{
    private static bool IsCleaningCombat =>
        ReloadGuards.IsReloading || RelaySlReloader.IsReloading || CombatReplayRebuild.IsReplaying;

    [HarmonyPatch(typeof(CombatState), nameof(CombatState.RemoveCreature))]
    private static class RemoveCreaturePatch
    {
        private static bool Prefix(CombatState __instance, Creature creature, bool unattach)
        {
            if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled || !IsCleaningCombat)
            {
                return true;
            }

            try
            {
                if (creature.CombatState == null)
                {
                    return false;
                }

                if (creature.CombatState != __instance)
                {
                    if (unattach)
                    {
                        creature.CombatState = null;
                    }

                    RelayLog.Warn($"重载清理时跳过错位生物: {creature}.");
                    return false;
                }

                if (!__instance.Enemies.Contains(creature) && !__instance.Allies.Contains(creature))
                {
                    if (unattach)
                    {
                        creature.CombatState = null;
                    }

                    return false;
                }
            }
            catch (Exception error)
            {
                RelayLog.Warn($"重载清理生物失败: {error.Message}");
                return false;
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(LocalContext), nameof(LocalContext.GetMe), typeof(ICombatState))]
    private static class GetMeCombatPatch
    {
        private static bool Prefix(ICombatState? combatState, ref Player? __result)
        {
            if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled || !IsCleaningCombat)
            {
                return true;
            }

            if (!LocalContext.NetId.HasValue || combatState == null)
            {
                __result = null;
                return false;
            }

            __result = combatState.GetPlayer(LocalContext.NetId.Value);
            return false;
        }
    }

    [HarmonyPatch(typeof(CardModel), nameof(CardModel.Owner), MethodType.Getter)]
    private static class CardOwnerPatch
    {
        private static void Postfix(ref Player? __result)
        {
            if (__result != null || !ModGuard.AllowsGameplay || !RelayConfig.Enabled)
            {
                return;
            }

            try
            {
                if (LocalContext.NetId is ulong netId)
                {
                    __result = RunManager.Instance?.State?.GetPlayer(netId);
                }
            }
            catch
            {
            }
        }
    }

    [HarmonyPatch(typeof(Hook), nameof(Hook.AfterCardChangedPiles))]
    private static class AfterCardChangedPilesPatch
    {
        private static bool Prefix(IRunState? runState, CardModel? card, ref Task __result)
        {
            if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
            {
                return true;
            }

            if (runState != null && card?.Owner != null)
            {
                return true;
            }

            RelayLog.Warn("跳过无主卡牌的牌堆切换回调.");
            __result = Task.CompletedTask;
            return false;
        }
    }
}
