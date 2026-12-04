using CombatSolver;
using CombatSolver.HotKernel;
using CombatSolver.HotSearch;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;

namespace OfflineSearchHarness;

internal struct PotionReplayLedger
{
    private int _spendHp;
    private int _paidCount;

    public void RecordUse(in CombatHotState before, in CombatHotState after, int slot,
        HotRules rules, in HotSearchPolicy policy)
    {
        if (!HotPotionPolicy.TryClassifyPotionUseForPass(
                in before, slot, before.Potions[slot], rules, policy.RootPotionCosts, in policy,
                allowPaidOptionalPotions: true, allowZeroCostOptionalPotions: true, allowForcedPotions: true,
                currentExplicitPotionCount: 0, maxPotionUses: -1, out _, out _, out _, out byte paidCount, out _))
            return;

        _spendHp += HotPotionPolicy.ComputePotionSpendHp(
            in before, in after, slot, rules, policy.RootPotionCosts, in policy);
        _paidCount += paidCount;
    }

    public readonly int NetCostCenti(in HotSearchPolicy policy)
        => HotPotionPolicy.ComputeNetPotionOpportunityCostCenti(_spendHp, _paidCount, in policy);
}

// Native potion instances keep their provenance even if a generated potion has the same ID as its predecessor.
internal sealed class NativePotionReplayLedger(Player player, HotRules rules, in HotSearchPolicy policy)
{
    private readonly PotionModel?[] _rootBelt = player.PotionSlots.ToArray();
    private readonly HotSearchPolicy _policy = policy;
    private PotionReplayLedger _ledger;

    public CombatHotState CaptureBelt(HotCombatOutcome outcome = HotCombatOutcome.Ongoing)
    {
        int slotCount = player.PotionSlots.Count;
        if (slotCount > HotLimits.MaxPotions)
            throw new InvalidOperationException($"Native potion belt has {slotCount} slots.");

        CombatHotState state = default;
        state.Player.MaxHp = player.Creature.MaxHp;
        state.PotionSlotCount = (byte)slotCount;
        state.TerminalOutcome = outcome;
        for (int slot = 0; slot < slotCount; slot++)
        {
            if (player.PotionSlots[slot] is not { } potion)
                continue;

            ushort defId = rules.GetPotionDefId(HotPotionCatalog.FindByEntry(potion.Id.Entry));
            if (defId == 0 || rules.Potions[defId].Entry != potion.Id.Entry)
            {
                int index = Array.FindIndex(rules.Potions, def => def.Entry == potion.Id.Entry);
                if (index <= 0)
                    throw new InvalidOperationException($"Native potion {potion.Id.Entry} has no definition in the fight root.");
                defId = (ushort)index;
            }

            state.Potions[slot] = defId;
            if (slot >= _rootBelt.Length || !ReferenceEquals(potion, _rootBelt[slot]))
                state.CombatGeneratedPotionMask |= (ushort)(1 << slot);
        }

        ushort regenDef = rules.GetPowerDefId(HotPowerId.RegenPower);
        if (regenDef != 0 && player.Creature.GetPower<RegenPower>() is { } regen)
        {
            state.PowerCount = 1;
            state.Powers[0] = new HotPower { PowerDefId = regenDef, Amount = regen.Amount };
        }

        return state;
    }

    public void RecordUse(in CombatHotState before, int slot, HotCombatOutcome outcome)
    {
        CombatHotState after = CaptureBelt(outcome);
        _ledger.RecordUse(in before, in after, slot, rules, in _policy);
    }

    public (int InventoryHp, int SpendCenti) Settle(HotCombatOutcome outcome)
    {
        CombatHotState final = CaptureBelt(outcome);
        int emptySlots = 0;
        for (int slot = 0; slot < final.PotionSlotCount; slot++)
        {
            if (final.Potions[slot] == 0)
                emptySlots++;
        }

        return (HotPotionPolicy.InventoryCreditHp(in final, emptySlots, in _policy), _ledger.NetCostCenti(in _policy));
    }
}
