using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Checksums;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Runs;

namespace StS2Relay.Client;

internal static class VanillaCombatReconciler
{
    private static HoldLease? _hostHealLease;
    private static DateTime _hostHealDeadlineUtc;

    public static bool MatchesCurrentState(NetFullCombatState snapshot)
    {
        try
        {
            CombatState? combat = CombatManager.Instance.DebugOnlyGetState();
            RunState? run = RunManager.Instance.State;
            if (combat == null || run == null || !CombatManager.Instance.IsInProgress)
            {
                return false;
            }

            NetFullCombatState current = NetFullCombatState.FromRun(run, null);
            current.lastExecutedActionId = snapshot.lastExecutedActionId;
            current.lastExecutedHookId = snapshot.lastExecutedHookId;
            uint currentHash = RunManager.Instance.ChecksumTracker.GenerateChecksum(current);
            uint hostHash = RunManager.Instance.ChecksumTracker.GenerateChecksum(snapshot);
            return currentHash == hostHash;
        }
        catch
        {
            return false;
        }
    }

    public static bool ApplySnapshot(NetFullCombatState snapshot)
    {
        if (MatchesCurrentState(snapshot))
        {
            EnsureLocalPlayPhase();
            ReconnectOverlay.Hide();
            return true;
        }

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

            HashSet<Creature> matchedCreatures = new();
            for (int creatureIndex = 0; creatureIndex < snapshot.Creatures.Count; creatureIndex++)
            {
                NetFullCombatState.CreatureState creatureState = snapshot.Creatures[creatureIndex];
                Creature? creature = FindCreature(combat, run, creatureState, matchedCreatures, creatureIndex);
                if (creature == null)
                {
                    continue;
                }

                matchedCreatures.Add(creature);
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
                creature.SetMaxHpInternal(creatureState.maxHp);
                creature.SetCurrentHpInternal(creatureState.currentHp);
                RestoreBlock(creature, creatureState.block);
            }

            foreach (Creature extra in combat.Creatures.Where(creature => !creature.IsPlayer && !matchedCreatures.Contains(creature)).ToList())
            {
                restore.Add(() => combat.AddCreature(extra));
                combat.RemoveCreature(extra);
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
                var oldPlayerRng = player.PlayerRng.ToSerializable();
                var oldRelicBag = player.RelicGrabBag.ToSerializable();
                restore.Add(() =>
                {
                    player.PlayerCombatState.Energy = oldEnergy;
                    player.PlayerCombatState.Stars = oldStars;
                    player.Gold = oldGold;
                    player.PlayerCombatState.TurnNumber = oldTurn;
                    player.PlayerCombatState.Phase = oldPhase;
                    player.PlayerRng.LoadFromSerializable(oldPlayerRng);
                    player.RelicGrabBag.LoadFromSerializable(oldRelicBag);
                });
                player.PlayerCombatState.Energy = playerState.energy;
                player.PlayerCombatState.Stars = playerState.stars;
                player.Gold = playerState.gold;
                player.PlayerCombatState.TurnNumber = playerState.turnNumber;
                player.PlayerCombatState.Phase = playerState.phase;
                ApplyPiles(player, playerState, restore);
                ApplyPotions(player, playerState, restore);
                ApplyRelics(player, playerState, restore);
                player.PlayerRng.LoadFromSerializable(playerState.rngSet);
                player.RelicGrabBag.LoadFromSerializable(playerState.relicGrabBag);
            }

            List<uint> oldChoiceIds = RunManager.Instance.PlayerChoiceSynchronizer.ChoiceIds.ToList();
            List<int> oldRewardIds = RunManager.Instance.RewardsSetSynchronizer.GetNextRewardIds().ToList();
            var oldRunRng = run.Rng.ToSerializable();
            restore.Add(() =>
            {
                run.Rng.LoadFromSerializable(oldRunRng);
                RunManager.Instance.PlayerChoiceSynchronizer.FastForwardChoiceIds(oldChoiceIds);
                RunManager.Instance.RewardsSetSynchronizer.FastForwardRewardIds(oldRewardIds);
            });
            if (snapshot.nextChoiceIds.Count > 0)
            {
                RunManager.Instance.PlayerChoiceSynchronizer.FastForwardChoiceIds(snapshot.nextChoiceIds);
            }

            if (snapshot.nextRewardIds.Count > 0)
            {
                RunManager.Instance.RewardsSetSynchronizer.FastForwardRewardIds(snapshot.nextRewardIds);
            }

            run.Rng.LoadFromSerializable(snapshot.Rng);
            if (snapshot.lastExecutedActionId.HasValue &&
                RunManager.Instance.ActionQueueSet.NextActionId <= snapshot.lastExecutedActionId.Value)
            {
                RunManager.Instance.ActionQueueSet.FastForwardNextActionId(snapshot.lastExecutedActionId.Value + 1);
            }

            if (snapshot.lastExecutedHookId.HasValue &&
                RunManager.Instance.ActionQueueSynchronizer.NextHookId <= snapshot.lastExecutedHookId.Value)
            {
                RunManager.Instance.ActionQueueSynchronizer.FastForwardHookId(snapshot.lastExecutedHookId.Value + 1);
            }

            NetFullCombatState projected = NetFullCombatState.FromRun(run, null);
            projected.lastExecutedActionId = snapshot.lastExecutedActionId;
            projected.lastExecutedHookId = snapshot.lastExecutedHookId;
            uint projectedHash = RunManager.Instance.ChecksumTracker.GenerateChecksum(projected);
            uint hostHash = RunManager.Instance.ChecksumTracker.GenerateChecksum(snapshot);
            if (projectedHash != hostHash)
            {
                RelayLog.Warn("投影校验和仍不一致, 回滚原位修复. " + DescribeMismatch(projected, snapshot));
                Rollback(restore);
                EnsureLocalPlayPhase();
                return false;
            }

            RefreshUi(run);
            EnsureLocalPlayPhase();
            ReconnectOverlay.Hide();
            return true;
        }
        catch (Exception error)
        {
            RelayLog.Error($"原位修复失败, 正在回滚: {error}");
            Rollback(restore);
            EnsureLocalPlayPhase();
            return false;
        }
        finally
        {
            lease.Dispose();
        }
    }

    public static void EnsureLocalPlayPhase()
    {
        try
        {
            if (!CombatManager.Instance.IsInProgress)
            {
                return;
            }

            if (RunManager.Instance.ActionQueueSynchronizer.CombatState != ActionSynchronizerCombatState.PlayPhase)
            {
                return;
            }

            RunState? run = RunManager.Instance.State;
            if (run == null)
            {
                return;
            }

            bool changed = false;
            foreach (Player player in run.Players)
            {
                PlayerCombatState? combat = player.PlayerCombatState;
                if (combat == null)
                {
                    continue;
                }

                if (combat.Phase is PlayerTurnPhase.Start or PlayerTurnPhase.AutoPrePlay)
                {
                    combat.Phase = PlayerTurnPhase.Play;
                    changed = true;
                }
            }

            if (changed)
            {
                RelayLog.Warn("出牌阶段已开始, 已把仍停在回合准备中的玩家切到可出牌.");
                RefreshUi(run);
            }
        }
        catch (Exception error)
        {
            RelayLog.Warn($"补齐可出牌阶段失败: {error.Message}");
        }
    }

    public static void ReleaseHostHealHold()
    {
        _hostHealLease?.Dispose();
        _hostHealLease = null;
        _hostHealDeadlineUtc = default;
    }

    public static void TickHostHealTimeout()
    {
        if (_hostHealLease != null &&
            _hostHealDeadlineUtc != default &&
            DateTime.UtcNow >= _hostHealDeadlineUtc)
        {
            ReleaseHostHealHold();
            ReconnectOverlay.Hide();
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
                _hostHealLease ??= SessionCoordinator.Acquire(HoldKind.DesyncHealingHold);
                _hostHealDeadlineUtc = DateTime.UtcNow.AddSeconds(30);
                ReconnectOverlay.Show("检测到状态分歧, 正在原位修复...");
                NetFullCombatState healState = snapshot;
                try
                {
                    if (CombatManager.Instance.IsInProgress && RunManager.Instance.State != null)
                    {
                        healState = NetFullCombatState.FromRun(RunManager.Instance.State, null);
                    }
                }
                catch (Exception error)
                {
                    RelayLog.Warn($"采集当前战斗快照失败, 改用校验和快照: {error.Message}");
                }

                RelayMessageHub.SendHealSnapshot(remoteId, local.id, healState);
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
                if (RunManager.Instance.NetService.Type == NetGameType.Host)
                {
                    RelayLog.Info("已拦截原版分歧踢人, 等待原位修复确认.");
                    return false;
                }

                bool ok = ApplySnapshot(message.senderCombatState);
                if (!ok)
                {
                    RelayLog.Warn("客机无法按房主快照原位修复, 将尝试战斗回放重建.");
                    INetGameService? service = RunManager.Instance.NetService;
                    if (service != null)
                    {
                        _ = CombatReplayRebuild.TryRebuildFromLiveCombatAsync(service, message.senderCombatState);
                        return false;
                    }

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

    private static Creature? FindCreature(
        CombatState combat,
        RunState run,
        NetFullCombatState.CreatureState state,
        HashSet<Creature> matchedCreatures,
        int index)
    {
        if (state.playerId.HasValue)
        {
            return run.Players.FirstOrDefault(player => player.NetId == state.playerId.Value)?.Creature;
        }

        if (index >= 0 && index < combat.Creatures.Count)
        {
            Creature indexed = combat.Creatures[index];
            if (!indexed.IsPlayer &&
                !matchedCreatures.Contains(indexed) &&
                indexed.Monster?.Id == state.monsterId)
            {
                return indexed;
            }
        }

        return combat.Creatures.FirstOrDefault(creature =>
            !creature.IsPlayer &&
            !matchedCreatures.Contains(creature) &&
            creature.Monster?.Id == state.monsterId);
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
        List<PowerModel> original = creature.Powers?.ToList() ?? new List<PowerModel>();
        List<(PowerModel Power, int Amount)> snapshotPowers = original
            .Select(power => (power, power.Amount))
            .ToList();
        restore.Add(() =>
        {
            foreach (PowerModel current in creature.Powers?.ToList() ?? new List<PowerModel>())
            {
                creature.RemovePowerInternal(current);
            }

            foreach ((PowerModel power, int amount) in snapshotPowers)
            {
                ApplyPowerAmount(creature, power, amount);
            }
        });

        foreach (PowerModel current in original)
        {
            creature.RemovePowerInternal(current);
        }

        foreach (NetFullCombatState.PowerState wanted in state.powers ?? new List<NetFullCombatState.PowerState>())
        {
            ApplyPowerAmount(creature, ModelDb.GetById<PowerModel>(wanted.id), wanted.amount);
        }
    }

    private static void ApplyPowerAmount(Creature creature, PowerModel power, int amount)
    {
        if (amount == 0)
        {
            return;
        }

        PowerModel canonical = power.IsMutable ? ModelDb.GetById<PowerModel>(power.Id) : power;
        PowerModel mutable = canonical.ToMutable();
        mutable.ApplyInternal(creature, amount, silent: true);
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

                if (cardState.keywords != null)
                {
                    foreach (CardKeyword keyword in cardState.keywords)
                    {
                        if (!card.Keywords.Contains(keyword))
                        {
                            card.AddKeyword(keyword);
                        }
                    }
                }

                if (cardState.affliction != null)
                {
                    AfflictionModel affliction = ModelDb.GetById<AfflictionModel>(cardState.affliction).ToMutable();
                    card.AfflictInternal(affliction, cardState.afflictionCount);
                }

                combat?.AddCard(card, player);
                pile.AddInternal(card, silent: true);
            }
        }
    }

    private static void ApplyPotions(Player player, NetFullCombatState.PlayerState state, List<Action> restore)
    {
        List<PotionModel> original = player.Potions.ToList();
        restore.Add(() =>
        {
            foreach (PotionModel potion in player.Potions.ToList())
            {
                player.RemovePotionInternal(potion);
            }

            foreach (PotionModel potion in original)
            {
                player.AddPotionInternal(potion, silent: true);
            }
        });

        foreach (PotionModel potion in player.Potions.ToList())
        {
            player.RemovePotionInternal(potion);
        }

        foreach (NetFullCombatState.PotionState potionState in state.potions)
        {
            PotionModel potion = ModelDb.GetById<PotionModel>(potionState.id).ToMutable();
            player.AddPotionInternal(potion, silent: true);
        }
    }

    private static void ApplyRelics(Player player, NetFullCombatState.PlayerState state, List<Action> restore)
    {
        List<RelicModel> original = player.Relics.ToList();
        restore.Add(() =>
        {
            foreach (RelicModel relic in player.Relics.ToList())
            {
                player.RemoveRelicInternal(relic, silent: true);
            }

            foreach (RelicModel relic in original)
            {
                player.AddRelicInternal(relic, silent: true);
            }
        });

        foreach (RelicModel relic in player.Relics.ToList())
        {
            player.RemoveRelicInternal(relic, silent: true);
        }

        foreach (NetFullCombatState.RelicState relicState in state.relics)
        {
            player.AddRelicInternal(RelicModel.FromSerializable(relicState.relic), silent: true);
        }
    }

    private static string DescribeMismatch(NetFullCombatState projected, NetFullCombatState snapshot)
    {
        List<string> diffs = new();
        int creatures = Math.Min(projected.Creatures.Count, snapshot.Creatures.Count);
        if (projected.Creatures.Count != snapshot.Creatures.Count)
        {
            diffs.Add($"creatures {projected.Creatures.Count}/{snapshot.Creatures.Count}");
        }

        for (int i = 0; i < creatures; i++)
        {
            NetFullCombatState.CreatureState left = projected.Creatures[i];
            NetFullCombatState.CreatureState right = snapshot.Creatures[i];
            if (left.currentHp != right.currentHp || left.block != right.block || left.maxHp != right.maxHp)
            {
                diffs.Add($"c{i} hp {left.currentHp}/{right.currentHp} blk {left.block}/{right.block}");
            }

            string leftPowers = string.Join(",", (left.powers ?? []).Select(power => power.id.Entry + ":" + power.amount));
            string rightPowers = string.Join(",", (right.powers ?? []).Select(power => power.id.Entry + ":" + power.amount));
            if (leftPowers != rightPowers)
            {
                diffs.Add($"c{i} powers {leftPowers} vs {rightPowers}");
            }
        }

        int players = Math.Min(projected.Players.Count, snapshot.Players.Count);
        for (int i = 0; i < players; i++)
        {
            NetFullCombatState.PlayerState left = projected.Players[i];
            NetFullCombatState.PlayerState right = snapshot.Players[i];
            if (left.gold != right.gold || left.energy != right.energy || left.turnNumber != right.turnNumber || left.phase != right.phase)
            {
                diffs.Add($"p{left.playerId} gold {left.gold}/{right.gold} energy {left.energy}/{right.energy} turn {left.turnNumber}/{right.turnNumber} phase {left.phase}/{right.phase}");
            }

            string leftPiles = string.Join(";", left.piles.Select(pile => pile.pileType + ":" + string.Join(",", pile.cards.Select(card => card.card.Id?.Entry ?? "?"))));
            string rightPiles = string.Join(";", right.piles.Select(pile => pile.pileType + ":" + string.Join(",", pile.cards.Select(card => card.card.Id?.Entry ?? "?"))));
            if (leftPiles != rightPiles)
            {
                diffs.Add($"p{left.playerId} piles");
            }

            string leftPotions = string.Join(",", left.potions.Select(potion => potion.id.Entry));
            string rightPotions = string.Join(",", right.potions.Select(potion => potion.id.Entry));
            if (leftPotions != rightPotions)
            {
                diffs.Add($"p{left.playerId} potions {leftPotions} vs {rightPotions}");
            }

            string leftRelics = string.Join(",", left.relics.Select(relic => relic.relic?.Id?.Entry ?? "?"));
            string rightRelics = string.Join(",", right.relics.Select(relic => relic.relic?.Id?.Entry ?? "?"));
            if (leftRelics != rightRelics)
            {
                diffs.Add($"p{left.playerId} relics {leftRelics} vs {rightRelics}");
            }
        }

        return diffs.Count == 0 ? "字段表面一致, 可能是 RNG/序号/关键词." : string.Join(" | ", diffs);
    }

    private static void RefreshUi(RunState run)
    {
        try
        {
            NPlayerHand? hand = NPlayerHand.Instance;
            if (hand != null)
            {
                hand.CancelAllCardPlay();
                Player? local = LocalContext.GetMe(run);
                CardPile? handPile = local != null ? CardPile.Get(PileType.Hand, local) : null;
                if (handPile != null)
                {
                    foreach (NCardHolder holder in hand.CardHolderContainer.GetChildren().OfType<NCardHolder>().ToList())
                    {
                        hand.RemoveCardHolder(holder);
                    }

                    foreach (CardModel card in handPile.Cards)
                    {
                        NCard? cardNode = NCard.Create(card);
                        if (cardNode != null)
                        {
                            hand.Add(cardNode);
                        }
                    }
                }
            }

            foreach (Player player in run.Players)
            {
                if (player.PlayerCombatState == null)
                {
                    continue;
                }

                player.PlayerCombatState.Hand.InvokeContentsChanged();
                player.PlayerCombatState.DrawPile.InvokeContentsChanged();
                player.PlayerCombatState.DiscardPile.InvokeContentsChanged();
                player.PlayerCombatState.ExhaustPile.InvokeContentsChanged();
                player.PlayerCombatState.PlayPile.InvokeContentsChanged();
            }
        }
        catch (Exception error)
        {
            RelayLog.Warn($"刷新战斗界面失败: {error.Message}");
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
