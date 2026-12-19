using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Checksums;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Runs;

namespace StS2Relay.Client;

internal static class VanillaCombatReconciler
{
    public static bool ApplySnapshot(NetFullCombatState snapshot)
    {
        HoldLease lease = SessionCoordinator.Acquire(HoldKind.DesyncHealingHold);
        ReconnectOverlay.Show("正在原位修复战斗状态...");
        List<Action> restore = new();
        try
        {
            CombatState? combat = CombatManager.Instance.DebugOnlyGetState();
            RunState? run = RunManager.Instance.State;
            if (combat == null || run == null)
            {
                return false;
            }

            foreach (NetFullCombatState.CreatureState creatureState in snapshot.Creatures)
            {
                Creature? creature = FindCreature(combat, run, creatureState);
                if (creature == null)
                {
                    continue;
                }

                int oldHp = creature.CurrentHp;
                int oldMax = creature.MaxHp;
                int oldBlock = creature.Block;
                restore.Add(() =>
                {
                    creature.SetMaxHpInternal(oldMax);
                    creature.SetCurrentHpInternal(oldHp);
                    RestoreBlock(creature, oldBlock);
                });
                creature.SetMaxHpInternal(creatureState.maxHp);
                creature.SetCurrentHpInternal(creatureState.currentHp);
                RestoreBlock(creature, creatureState.block);
                ApplyPowers(creature, creatureState, restore);
            }

            foreach (NetFullCombatState.PlayerState playerState in snapshot.Players)
            {
                Player? player = run.Players.FirstOrDefault(item => item.NetId == playerState.playerId);
                if (player?.PlayerCombatState == null)
                {
                    continue;
                }

                int oldEnergy = player.PlayerCombatState.Energy;
                int oldStars = player.PlayerCombatState.Stars;
                int oldGold = player.Gold;
                int oldTurn = player.PlayerCombatState.TurnNumber;
                PlayerTurnPhase oldPhase = player.PlayerCombatState.Phase;
                restore.Add(() =>
                {
                    player.PlayerCombatState.Energy = oldEnergy;
                    player.PlayerCombatState.Stars = oldStars;
                    player.Gold = oldGold;
                    player.PlayerCombatState.TurnNumber = oldTurn;
                    player.PlayerCombatState.Phase = oldPhase;
                });
                player.PlayerCombatState.Energy = playerState.energy;
                player.PlayerCombatState.Stars = playerState.stars;
                player.Gold = playerState.gold;
                player.PlayerCombatState.TurnNumber = playerState.turnNumber;
                player.PlayerCombatState.Phase = playerState.phase;
                ApplyPiles(player, playerState, restore);
                player.PlayerRng.LoadFromSerializable(playerState.rngSet);
                player.RelicGrabBag.LoadFromSerializable(playerState.relicGrabBag);
            }

            run.Rng.LoadFromSerializable(snapshot.Rng);
            NetFullCombatState projected = NetFullCombatState.FromRun(run, null);
            uint projectedHash = RunManager.Instance.ChecksumTracker.GenerateChecksum(projected);
            uint hostHash = RunManager.Instance.ChecksumTracker.GenerateChecksum(snapshot);
            if (projectedHash != hostHash)
            {
                RelayLog.Warn("投影校验和仍不一致, 回滚原位修复.");
                Rollback(restore);
                return false;
            }

            RefreshUi();
            ReconnectOverlay.Hide();
            return true;
        }
        catch (Exception error)
        {
            RelayLog.Error($"原位修复失败, 正在回滚: {error.Message}");
            Rollback(restore);
            return false;
        }
        finally
        {
            lease.Dispose();
        }
    }

    [HarmonyPatch(typeof(ChecksumTracker), "CompareChecksums")]
    private static class CompareChecksumsPatch
    {
        private static bool Prefix(object localChecksum, NetChecksumData remoteChecksum, ulong remoteId)
        {
            if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
            {
                return true;
            }

            try
            {
                if (!TryReadLocal(localChecksum, out NetChecksumData local, out NetFullCombatState snapshot))
                {
                    return true;
                }

                if (local.checksum == remoteChecksum.checksum)
                {
                    return true;
                }

                RelayLog.Warn($"校验和分歧, 开始原位自愈. 本地 {local.checksum}, 远端 {remoteChecksum.checksum}.");
                SessionCoordinator.Acquire(HoldKind.DesyncHealingHold);
                ReconnectOverlay.Show("检测到状态分歧, 正在原位修复...");
                RelayMessageHub.SendHealSnapshot(remoteId, local.id, snapshot);
                return false;
            }
            catch (Exception error)
            {
                RelayLog.Warn($"校验和自愈失败: {error.Message}");
                return true;
            }
        }
    }

    [HarmonyPatch(typeof(ChecksumTracker), "OnReceivedStateDivergenceMessage")]
    private static class DivergencePatch
    {
        private static bool Prefix(StateDivergenceMessage message)
        {
            if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
            {
                return true;
            }

            try
            {
                if (RunManager.Instance.NetService.Type == MegaCrit.Sts2.Core.Multiplayer.Game.NetGameType.Host)
                {
                    RelayLog.Info("已拦截原版分歧踢人, 等待原位修复确认.");
                    return false;
                }

                bool ok = ApplySnapshot(message.senderCombatState);
                if (!ok)
                {
                    RelayLog.Warn("客机无法按房主快照原位修复.");
                    return true;
                }

                return false;
            }
            catch (Exception error)
            {
                RelayLog.Warn($"分歧消息处理失败: {error.Message}");
                return true;
            }
        }
    }

    private static bool TryReadLocal(object localChecksum, out NetChecksumData data, out NetFullCombatState snapshot)
    {
        data = default;
        snapshot = null!;
        object? dataValue = AccessTools.Field(localChecksum.GetType(), "data")?.GetValue(localChecksum)
            ?? AccessTools.Property(localChecksum.GetType(), "data")?.GetValue(localChecksum);
        object? stateValue = AccessTools.Field(localChecksum.GetType(), "fullState")?.GetValue(localChecksum)
            ?? AccessTools.Property(localChecksum.GetType(), "fullState")?.GetValue(localChecksum);
        if (dataValue is NetChecksumData checksum && stateValue is NetFullCombatState fullState)
        {
            data = checksum;
            snapshot = fullState;
            return true;
        }

        return false;
    }

    private static Creature? FindCreature(CombatState combat, RunState run, NetFullCombatState.CreatureState state)
    {
        if (state.playerId.HasValue)
        {
            return run.Players.FirstOrDefault(player => player.NetId == state.playerId.Value)?.Creature;
        }

        return combat.Enemies.FirstOrDefault(enemy => enemy.Monster?.Id == state.monsterId);
    }

    private static void RestoreBlock(Creature creature, int block)
    {
        if (creature.Block > block)
        {
            creature.LoseBlockInternal(creature.Block - block);
        }
        else if (creature.Block < block)
        {
            creature.GainBlockInternal(block - creature.Block);
        }
    }

    private static void ApplyPowers(
        Creature creature,
        NetFullCombatState.CreatureState state,
        List<Action> restore)
    {
        Dictionary<string, int> wanted = state.powers.ToDictionary(power => power.id.Entry, power => power.amount);
        foreach (PowerModel power in creature.Powers.ToList())
        {
            if (!wanted.ContainsKey(power.Id.Entry))
            {
                int amount = power.Amount;
                restore.Add(() => creature.ApplyPowerInternal(power.ToMutable(amount)));
                creature.RemovePowerInternal(power);
            }
        }

        foreach (NetFullCombatState.PowerState powerState in state.powers)
        {
            PowerModel? existing = creature.GetPower(powerState.id);
            if (existing != null)
            {
                int old = existing.Amount;
                restore.Add(() => existing.SetAmount(old));
                existing.SetAmount(powerState.amount);
                continue;
            }

            PowerModel mutable = ModelDb.GetById<PowerModel>(powerState.id).ToMutable(powerState.amount);
            creature.ApplyPowerInternal(mutable);
            restore.Add(() =>
            {
                PowerModel? added = creature.GetPower(powerState.id);
                if (added != null)
                {
                    creature.RemovePowerInternal(added);
                }
            });
        }
    }

    private static void ApplyPiles(Player player, NetFullCombatState.PlayerState state, List<Action> restore)
    {
        foreach (NetFullCombatState.CombatPileState pileState in state.piles)
        {
            CardPile? pile = CardPile.Get(pileState.pileType, player);
            if (pile == null)
            {
                continue;
            }

            CombatState? combat = CombatManager.Instance.DebugOnlyGetState();
            List<CardModel> snapshot = pile.Cards.ToList();
            restore.Add(() =>
            {
                pile.Clear(silent: true);
                foreach (CardModel card in snapshot)
                {
                    if (combat != null && !combat.ContainsCard(card))
                    {
                        combat.AddCard(card, player);
                    }

                    pile.AddInternal(card, silent: true);
                }
            });

            pile.Clear(silent: true);
            foreach (CardModel oldCard in snapshot)
            {
                combat?.RemoveCard(oldCard);
            }

            foreach (NetFullCombatState.CardState cardState in pileState.cards)
            {
                CardModel card = CardModel.FromSerializable(cardState.card);
                if (cardState.energyCost.HasValue)
                {
                    card.EnergyCost.SetCustomBaseCost(cardState.energyCost.Value);
                }

                combat?.AddCard(card, player);
                pile.AddInternal(card, silent: true);
            }
        }
    }

    private static void RefreshUi()
    {
        try
        {
            NPlayerHand.Instance?.CancelAllCardPlay();
        }
        catch
        {
        }
    }

    private static void Rollback(List<Action> restore)
    {
        for (int i = restore.Count - 1; i >= 0; i--)
        {
            try
            {
                restore[i]();
            }
            catch
            {
            }
        }
    }
}
