using CombatSolver.HotKernel;
using MegaCrit.Sts2.Core.Entities.Cards;

namespace CombatSolver.HotSearch;

internal readonly record struct HotRouteIncumbentStep(
    HotHash128 ParentHash,
    HotAction Action,
    HotChoiceSelection[] Choices);

internal sealed record HotRouteIncumbent(
    SolverResult Result,
    HotRouteKey Key,
    IReadOnlyList<HotRouteIncumbentStep> Steps);

internal static class HotRouteIncumbentReplay
{
    // The caller admits candidates only from the same full root, including battle history and rules.
    public static bool TryReplay(
        CombatRootSnapshot root,
        SolverDisplayNames displayNames,
        BattleDamageSnapshot battleDamage,
        SearchPolicySnapshot policy,
        SolverResult prior,
        CancellationToken cancellationToken,
        out HotRouteIncumbent? incumbent)
    {
        incumbent = null;
        if (prior.StartTurnNumber != root.StartTurnNumber
            || !prior.CombatEndedTurn.HasValue || !prior.Snapshot.AllEnemiesDead || prior.Snapshot.PlayerDead
            || cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        HotRootBundle bundle = root.HotRoot;
        var replay = new Replay(root, displayNames, battleDamage, policy, bundle, cancellationToken);
        try
        {
            if (!replay.TryVerify(prior, out HotRouteIncumbentStep[] steps, out HotRouteKey key)
                || cancellationToken.IsCancellationRequested)
                return false;

            var metrics = default(HotMaterializeMetrics) with
            {
                SearchedTurns = Math.Max(1, key.CombatEndedTurn - root.StartTurnNumber + 1),
                PotionHpRequired = key.OptionalPotionStrategicCost,
            };
            SolverResult verified = HotPlanMaterializer.MaterializeFromSteps(
                root, displayNames, battleDamage, policy, bundle, in replay.Policy, replay.RootCosts,
                steps.Select(step => step.Action).ToArray(),
                steps.Select(step => step.Choices).ToArray(),
                in key, in metrics);
            verified.SingleSessionSearch = true;
            verified.AssertCompleteTurnOutcomes();
            incumbent = new HotRouteIncumbent(verified, key, steps);
            return true;
        }
        catch (HotCapacityExceededException)
        {
            return false;
        }
    }

    // Re-roots the combat after replaying `actions` (a prefix of any route, won or lost) from the root.
    public static bool TryAdvance(
        CombatRootSnapshot root,
        SolverDisplayNames displayNames,
        BattleDamageSnapshot battleDamage,
        SearchPolicySnapshot policy,
        IReadOnlyList<PlanAction> actions,
        CancellationToken cancellationToken,
        out CombatRootSnapshot? advanced,
        out BattleDamageSnapshot advancedDamage)
    {
        advanced = null;
        advancedDamage = battleDamage;
        var replay = new Replay(root, displayNames, battleDamage, policy, root.HotRoot, cancellationToken);
        List<HotRouteIncumbentStep> path = new(actions.Count);
        Cursor cursor;
        try
        {
            if (!replay.TryWalk(actions, path, out cursor) || cursor.State.TerminalOutcome != HotCombatOutcome.Ongoing)
                return false;
            replay.PrepareRoot(ref cursor);
        }
        catch (HotCapacityExceededException)
        {
            return false;
        }
        // A live capture starts these two search-local counters at zero and carries the battle totals separately.
        CombatHotState state = cursor.State;
        int hpLost = (int)state.Counters[(int)HotCounterSlot.PlayerCumulativeHpLost];
        int recovered = (int)state.Counters[(int)HotCounterSlot.PlayerRecoveredHp];
        state.Counters[(int)HotCounterSlot.PlayerCumulativeHpLost] = 0;
        state.Counters[(int)HotCounterSlot.PlayerRecoveredHp] = 0;
        string[] drunk = actions.Where(action => action.Kind == PlanActionKind.UsePotion)
            .Select(action => action.PotionId ?? "").ToArray();
        advancedDamage = battleDamage with
        {
            HpLostSoFar = battleDamage.HpLostSoFar + hpLost,
            HpRecoveredOrGainedSoFar = battleDamage.HpRecoveredOrGainedSoFar + recovered,
            PotionsUsedSoFar = battleDamage.PotionsUsedSoFar + cursor.Potions,
            PotionIdsUsedSoFar = [.. battleDamage.PotionIdsUsedSoFar, .. drunk],
        };
        advanced = root.AdvanceTo(new HotRootBundle(root.HotRoot.Rules, state, cursor.Cold));
        return true;
    }

    // Replays a whole route from the root and materializes it as one ordinary result (any outcome).
    public static bool TryMaterializeRoute(
        CombatRootSnapshot root,
        SolverDisplayNames displayNames,
        BattleDamageSnapshot battleDamage,
        SearchPolicySnapshot policy,
        IReadOnlyList<PlanAction> actions,
        CancellationToken cancellationToken,
        out SolverResult? result)
    {
        result = null;
        var replay = new Replay(root, displayNames, battleDamage, policy, root.HotRoot, cancellationToken);
        List<HotRouteIncumbentStep> path = new(actions.Count);
        try
        {
            if (!replay.TryWalk(actions, path, out Cursor cursor) || cursor.State.TerminalOutcome == HotCombatOutcome.Ongoing)
                return false;
            HotRouteKey key = replay.CaptureKey(in cursor, path.Count);
            var metrics = default(HotMaterializeMetrics) with
            {
                SearchedTurns = Math.Max(1, cursor.State.PlayerTurnNumber - root.StartTurnNumber + 1),
                PotionHpRequired = key.OptionalPotionStrategicCost,
            };
            result = HotPlanMaterializer.MaterializeFromSteps(
                root, displayNames, battleDamage, policy, root.HotRoot, in replay.Policy, replay.RootCosts,
                path.Select(step => step.Action).ToArray(), path.Select(step => step.Choices).ToArray(),
                in key, in metrics);
            result.AssertCompleteTurnOutcomes();
            return true;
        }
        catch (HotCapacityExceededException)
        {
            return false;
        }
    }

    private struct Cursor
    {
        public CombatHotState State;
        public HotColdSidecar? Cold;
        public ushort PotionMask;
        public byte Potions;
        public byte ExplicitPotions;
        public byte PaidPotions;
        public byte Ambergris;
        public short PotionCost;
    }

    private readonly record struct HistoryStep(
        RustKernelActionTraceDto Trace,
        bool IsTurnSetup,
        bool IsGeneratedPotion,
        bool DeletePotion,
        IReadOnlyList<PlanCardChoice> ExpectedChoices,
        HotChoiceSelection[] Choices);

    private sealed class Replay
    {
        public readonly HotSearchPolicy Policy;
        public readonly short[] RootCosts;

        private readonly HotRootBundle _bundle;
        private readonly HotRules _rules;
        private readonly SolverDisplayNames _displayNames;
        private readonly CancellationToken _cancellation;
        private readonly HotExecScratch _scratch = new();
        private readonly HotEvalLookup _lookup;
        private readonly byte[] _packed = new byte[HotLimits.MaxPackedStateBytes];
        private readonly bool _optionalPotions;

        public Replay(
            CombatRootSnapshot root,
            SolverDisplayNames displayNames,
            BattleDamageSnapshot battleDamage,
            SearchPolicySnapshot policy,
            HotRootBundle bundle,
            CancellationToken cancellation)
        {
            _bundle = bundle;
            _rules = bundle.Rules;
            _displayNames = displayNames;
            _cancellation = cancellation;
            _lookup = new HotEvalLookup(_rules);
            CombatHotState state = bundle.RootState;
            RootCosts = HotPotionPolicy.BuildRootSlotCosts(root, in state, _rules, policy.PotionStrategy.Thresholds);
            Policy = new HotSearchPolicy(root, battleDamage, policy, _rules, in state, RootCosts);
            _optionalPotions = Policy.EffectivePotionPolicy != SolverPotionPolicy.Disabled;
        }

        public bool TryVerify(SolverResult prior, out HotRouteIncumbentStep[] steps, out HotRouteKey key)
        {
            steps = [];
            key = default;
            var initial = new Cursor { State = _bundle.RootState, Cold = _bundle.RootCold };
            Cursor reference = initial;
            bool hasSetup = HotCombatEngine.HasPendingTurnSetup(in reference.State);
            if (!hasSetup && (prior.TurnSetupPlayState != null || prior.TurnSetupChoices.Count != 0))
                return false;

            IReadOnlyList<PlanAction> actions = prior.BestNode.Actions;
            var history = new HistoryStep[actions.Count + (hasSetup ? 1 : 0)];
            var path = new List<HotRouteIncumbentStep>(history.Length);
            bool deletesPotion = false;
            for (int i = 0; i < history.Length; i++)
            {
                if (_cancellation.IsCancellationRequested || reference.State.TerminalOutcome != HotCombatOutcome.Ongoing)
                    return false;

                HotHash128 hash = PrepareBoundary(ref reference);
                bool isSetup = hasSetup && i == 0;
                PlanAction? plan = isSetup ? null : actions[i - (hasSetup ? 1 : 0)];
                if (plan != null && (plan.NestedChoicesBeforePrimary < 0
                    || plan.NestedChoicesBeforePrimary > (plan.NestedChoices?.Count ?? 0)))
                    return false;
                IReadOnlyList<PlanCardChoice> expectedChoices = plan == null
                    ? prior.TurnSetupChoices
                    : plan.GetActionChoicesInExecutionOrder().Concat(plan.TurnStartChoices ?? []).ToArray();
                RustKernelActionTraceDto trace = ToReplayTrace(plan, reference.State.PlayerTurnNumber, expectedChoices);
                if (!Resolve(in reference, trace, i, isSetup, expectedChoices, out HotAction action, out HotChoiceSelection[] choices))
                    return false;

                bool generated = IsGeneratedPotion(in reference.State, action);
                bool delete = false;
                if (action.Kind == HotActionKind.UsePotion && !PotionAllowed(in reference, action, out _))
                {
                    // A slot directive cannot delete a later generated potion, even with the same potion ID.
                    if (generated)
                        return false;
                    delete = true;
                    deletesPotion = true;
                }

                if (action.TargetEnemySlot >= 0 && trace.TargetCombatId is not (> 0 and < uint.MaxValue))
                {
                    uint actualTargetId = reference.State.Enemies[action.TargetEnemySlot].Vital.CombatId;
                    if (actualTargetId > 0 && actualTargetId < uint.MaxValue)
                        trace = trace with { TargetCombatId = actualTargetId };
                }
                if (!Execute(ref reference, action, choices, enforcePolicy: false))
                    return false;
                history[i] = new HistoryStep(trace, isSetup, generated, delete, expectedChoices, choices);
                path.Add(new HotRouteIncumbentStep(hash, action, choices));
            }

            HotRouteKey baseline = Capture(in reference, path.Count);
            if (!baseline.Won || !baseline.Survives || baseline.PlayerHp != prior.Snapshot.PlayerHp
                || baseline.EndPlayerMaxHp != prior.Snapshot.PlayerMaxHp
                || reference.State.PlayerTurnNumber != prior.Snapshot.Turn
                || reference.State.Counters[(int)HotCounterSlot.PlayerCumulativeHpLost] != prior.Snapshot.CumulativePlayerHpLost)
            {
                return false;
            }

            ushort missing = (ushort)(Policy.ForcedPotionSlotMask & ~baseline.PotionMask);
            if (missing == 0 && !deletesPotion)
            {
                if (!HotPotionPolicy.SatisfiesHardConstraints(in baseline, in Policy)
                    || !Policy.AllowsBrightestFlame(reference.State.BrightestFlameMaxHpSpent))
                    return false;
                key = baseline;
            }
            else
            {
                path.Clear();
                HistoryStep[] retained = deletesPotion ? history.Where(step => !step.DeletePotion).ToArray() : history;
                if (!TryRepair(in initial, retained, 0, missing, insertedCount: 0, in baseline, path, out key))
                    return false;
            }

            steps = path.ToArray();
            return true;
        }

        public bool TryWalk(IReadOnlyList<PlanAction> actions, List<HotRouteIncumbentStep> path, out Cursor cursor)
        {
            cursor = new Cursor { State = _bundle.RootState, Cold = _bundle.RootCold };
            if (HotCombatEngine.HasPendingTurnSetup(in cursor.State))
                return false;
            for (int i = 0; i < actions.Count; i++)
            {
                if (_cancellation.IsCancellationRequested || cursor.State.TerminalOutcome != HotCombatOutcome.Ongoing)
                    return false;
                HotHash128 hash = PrepareBoundary(ref cursor);
                PlanAction plan = actions[i];
                if (plan.NestedChoicesBeforePrimary < 0 || plan.NestedChoicesBeforePrimary > (plan.NestedChoices?.Count ?? 0))
                    return false;
                IReadOnlyList<PlanCardChoice> expected =
                    plan.GetActionChoicesInExecutionOrder().Concat(plan.TurnStartChoices ?? []).ToArray();
                RustKernelActionTraceDto trace = ToReplayTrace(plan, cursor.State.PlayerTurnNumber, expected);
                if (!Resolve(in cursor, trace, i, setup: false, expected, out HotAction action, out HotChoiceSelection[] choices)
                    || !Execute(ref cursor, action, choices, enforcePolicy: false))
                    return false;
                path.Add(new HotRouteIncumbentStep(hash, action, choices));
            }
            return true;
        }

        public void PrepareRoot(ref Cursor cursor) => PrepareBoundary(ref cursor);

        public HotRouteKey CaptureKey(in Cursor cursor, int count) => Capture(in cursor, count);

        private bool TryRepair(
            in Cursor origin,
            HistoryStep[] history,
            int start,
            ushort missing,
            int insertedCount,
            in HotRouteKey baseline,
            List<HotRouteIncumbentStep> path,
            out HotRouteKey key)
        {
            key = default;
            Cursor cursor = origin;
            int depth = path.Count;
            for (int i = start; i < history.Length; i++)
            {
                if (_cancellation.IsCancellationRequested || cursor.State.TerminalOutcome != HotCombatOutcome.Ongoing)
                    break;

                HotHash128 hash = PrepareBoundary(ref cursor);
                if (missing != 0 && TryInsert(in cursor, hash, history, i, missing, insertedCount, in baseline, path, out key))
                    return true;

                HistoryStep step = history[i];
                if ((step.Trace.TargetIndex >= 0 && step.Trace.TargetCombatId is not (> 0 and < uint.MaxValue))
                    || (step.Trace.Kind == nameof(PlanActionKind.PlayCard) && string.IsNullOrEmpty(step.Trace.ReplayCardStateKey))
                    || !Resolve(in cursor, step.Trace, i, step.IsTurnSetup, step.ExpectedChoices, out HotAction action, out HotChoiceSelection[] choices)
                    || IsGeneratedPotion(in cursor.State, action) != step.IsGeneratedPotion
                    || !SameChoiceKindsAndDefinitions(step.Choices, choices)
                    || !Execute(ref cursor, action, choices, enforcePolicy: true))
                {
                    break;
                }

                path.Add(new HotRouteIncumbentStep(hash, action, choices));
                if (i == history.Length - 1 && missing == 0)
                {
                    HotRouteKey repaired = Capture(in cursor, path.Count);
                    if (PreservesQuality(in repaired, in baseline, insertedCount))
                    {
                        key = repaired;
                        return true;
                    }
                }
            }
            path.RemoveRange(depth, path.Count - depth);
            return false;
        }

        private bool TryInsert(
            in Cursor cursor,
            HotHash128 hash,
            HistoryStep[] history,
            int resumeAt,
            ushort missing,
            int insertedCount,
            in HotRouteKey baseline,
            List<HotRouteIncumbentStep> path,
            out HotRouteKey key)
        {
            key = default;
            Span<HotAction> legal = stackalloc HotAction[(HotLimits.MaxCards + HotLimits.MaxPotions) * HotLimits.MaxEnemies + 1];
            int count = HotCombatEngine.EnumerateLegalActions(in cursor.State, cursor.Cold, _rules, legal, includePotions: true);
            foreach (HotAction action in legal[..count])
            {
                if (action.Kind != HotActionKind.UsePotion)
                    continue;
                int slot = action.SlotOrHandIdx;
                int bit = 1 << slot;
                if ((missing & bit) == 0 || IsGeneratedPotion(in cursor.State, action)
                    || cursor.State.Potions[slot] != Policy.ForcedRootPotionDefs[slot])
                {
                    continue;
                }

                if (TryInsertPotion(in cursor, hash, action, history, resumeAt, (ushort)(missing & ~bit),
                    insertedCount + 1, in baseline, path, out key))
                {
                    return true;
                }
            }
            return false;
        }

        private bool TryInsertPotion(
            in Cursor origin,
            HotHash128 hash,
            HotAction action,
            HistoryStep[] history,
            int resumeAt,
            ushort missing,
            int insertedCount,
            in HotRouteKey baseline,
            List<HotRouteIncumbentStep> path,
            out HotRouteKey key)
        {
            key = default;
            if (!PotionAllowed(in origin, action, out byte paid) || paid != 0)
                return false;

            Span<HotChoiceSelection> options = stackalloc HotChoiceSelection[HotLimits.MaxCards + 1];
            var pending = new Stack<HotChoiceSelection[]>();
            pending.Push([]);
            while (!_cancellation.IsCancellationRequested && pending.TryPop(out HotChoiceSelection[]? choices))
            {
                Cursor next = origin;
                HotStepResult step = HotCombatEngine.Step(ref next.State, ref next.Cold, _rules, _scratch, action, choices);
                if (step.NeedsChoice && choices.Length < HotLimits.MaxChoicesPerAction)
                {
                    int count = HotCombatEngine.EnumerateChoiceOptions(in next.State, next.Cold, _rules, _scratch, options);
                    for (int i = count - 1; i >= 0; i--)
                    {
                        var extension = new HotChoiceSelection[choices.Length + 1];
                        choices.CopyTo(extension, 0);
                        extension[^1] = options[i];
                        pending.Push(extension);
                    }
                }
                else if (step.Executed && !step.NeedsChoice
                    && next.State.TerminalOutcome == HotCombatOutcome.Ongoing
                    && Policy.AllowsBrightestFlame(next.State.BrightestFlameMaxHpSpent))
                {
                    AccountStep(ref next, in origin.State, action, paid);
                    path.Add(new HotRouteIncumbentStep(hash, action, choices));
                    if (TryRepair(in next, history, resumeAt, missing, insertedCount, in baseline, path, out key))
                        return true;
                    path.RemoveAt(path.Count - 1);
                }
            }
            return false;
        }

        private HotHash128 PrepareBoundary(ref Cursor cursor)
        {
            int length = HotStatePacker.Pack(ref cursor.State, ref cursor.Cold, _packed, canonicalize: true);
            HotHash128 hash = HotHash.ComputeHash(_packed.AsSpan(0, length), cursor.Cold);
            HotParallelExpander.AssignDeterministicCardUids(ref cursor.State);
            return hash;
        }

        private bool Resolve(
            in Cursor cursor,
            RustKernelActionTraceDto trace,
            int index,
            bool setup,
            IReadOnlyList<PlanCardChoice> expectedChoices,
            out HotAction action,
            out HotChoiceSelection[] choices)
        {
            action = HotAction.TurnSetup();
            choices = [];
            if (cursor.State.PlayerTurnNumber != trace.Turn
                || (setup != HotCombatEngine.HasPendingTurnSetup(in cursor.State)))
                return false;
            if (!setup && !InCombatRustKernelResultMaterializer.TryResolveHotAction(
                in cursor.State, cursor.Cold, _rules, trace, index, out action, out _))
                return false;
            if (action.Kind == HotActionKind.PlayCard)
            {
                ref readonly HotCard card = ref cursor.State.Cards[action.SlotOrHandIdx];
                bool needsEnemy = HotCombatEngine.GetEffectiveCardTargetType(
                    in cursor.State, in card, _rules.Cards[card.CardDefId], _rules) == TargetType.AnyEnemy;
                if (needsEnemy != (action.TargetEnemySlot >= 0))
                    return false;
            }
            if (!InCombatRustKernelResultMaterializer.TryResolveStepChoices(
                in cursor.State, cursor.Cold, _rules, _scratch, action, trace.Choices, index, out choices, out _))
                return false;
            if (choices.Length == 0)
                return expectedChoices.Count == 0;

            List<PlanCardChoice> actualChoices = HotPlanMaterializer.MaterializeChoicesForAction(
                in cursor.State, cursor.Cold, _rules, _displayNames, action, choices,
                timingOverride: setup ? PlanChoiceTiming.PlayerTurnStart : null);
            if (actualChoices.Count != expectedChoices.Count)
                return false;
            for (int i = 0; i < actualChoices.Count; i++)
            {
                PlanCardChoice actual = actualChoices[i];
                PlanCardChoice expected = expectedChoices[i];
                if (actual.SourceId != expected.SourceId || actual.ContextId != expected.ContextId
                    || actual.Timing != expected.Timing || actual.Effect != expected.Effect
                    || actual.SourcePile != expected.SourcePile || actual.Cards.Count != expected.Cards.Count)
                    return false;
                for (int j = 0; j < actual.Cards.Count; j++)
                {
                    PlanCardToken oldCard = expected.Cards[j];
                    PlanCardToken newCard = actual.Cards[j];
                    if (newCard.CardId != oldCard.CardId || newCard.UpgradeLevel != oldCard.UpgradeLevel
                        || (!string.IsNullOrEmpty(oldCard.StateKey) && newCard.StateKey != oldCard.StateKey))
                        return false;
                }
            }
            return true;
        }

        private bool PotionAllowed(in Cursor cursor, HotAction action, out byte paid)
        {
            int slot = action.SlotOrHandIdx;
            return HotPotionPolicy.TryClassifyPotionUseForPass(
                in cursor.State, slot, cursor.State.Potions[slot], _rules, RootCosts, in Policy,
                _optionalPotions, _optionalPotions, Policy.HasForcedDirectives,
                cursor.ExplicitPotions, maxPotionUses: -1, out _, out _, out _, out paid, out _);
        }

        private bool Execute(
            ref Cursor cursor,
            HotAction action,
            ReadOnlySpan<HotChoiceSelection> choices,
            bool enforcePolicy)
        {
            byte paid = 0;
            if (action.Kind == HotActionKind.UsePotion && !PotionAllowed(in cursor, action, out paid))
            {
                if (enforcePolicy)
                    return false;
                paid = (byte)(RootCosts[action.SlotOrHandIdx] > 0 ? 1 : 0);
            }

            CombatHotState before = cursor.State;
            HotStepResult step = HotCombatEngine.Step(ref cursor.State, ref cursor.Cold, _rules, _scratch, action, choices);
            if (!step.Executed || step.NeedsChoice
                || (enforcePolicy && !Policy.AllowsBrightestFlame(cursor.State.BrightestFlameMaxHpSpent)))
                return false;
            AccountStep(ref cursor, in before, action, paid);
            return true;
        }

        private void AccountStep(ref Cursor cursor, in CombatHotState before, HotAction action, byte paid)
        {
            int explicitSlot = action.Kind == HotActionKind.UsePotion ? action.SlotOrHandIdx : -1;
            byte explicitDelta = 0;
            if (explicitSlot >= 0)
            {
                explicitDelta = 1;
                cursor.ExplicitPotions = Increment(cursor.ExplicitPotions);
                cursor.PaidPotions = Increment(cursor.PaidPotions, paid);
                int cost = HotPotionPolicy.ComputePotionSpendHp(in before, in cursor.State, explicitSlot, _rules, RootCosts, in Policy);
                cursor.PotionCost = (short)Math.Clamp(cursor.PotionCost + cost, 0, short.MaxValue);
                if (!IsGeneratedPotion(in before, action))
                    cursor.PotionMask |= (ushort)(1 << explicitSlot);
                if (HotPotionPolicy.ResolvePotionId(_rules.Potions[before.Potions[explicitSlot]]) == HotCustomPotionId.Ambergris)
                    cursor.Ambergris = Increment(cursor.Ambergris);
            }
            byte automaticDelta = HotParallelExpander.DetectAutoPotionDelta(in before, in cursor.State, explicitDelta);
            cursor.Potions = Increment(cursor.Potions, explicitDelta + automaticDelta);
        }

        private HotRouteKey Capture(in Cursor cursor, int count)
        {
            HotFastSummary summary = HotEvaluator.ExtractStage1(in cursor.State, in Policy);
            int potionCostCenti = HotPotionPolicy.ComputeNetPotionOpportunityCostCenti(cursor.PotionCost, cursor.PaidPotions, in Policy);
            HotEvaluator.EvaluateState(in cursor.State, cursor.Cold, _rules, in Policy, in _lookup, in summary,
                potionCostCenti, count, HotEvalMode.Balanced, out HotEvalFeatures features);

            HotNodeFlags flags = HotNodeFlags.None;
            if (summary.ForfeitsGold)
                flags |= HotNodeFlags.ForfeitsGold;
            if (summary.AllGrowthTargetsSatisfied)
                flags |= HotNodeFlags.AllGrowthTargetsSatisfied;
            if (summary.AllRelicTargetsSatisfied)
                flags |= HotNodeFlags.AllRelicTargetsSatisfied;
            var node = new HotSearchNode
            {
                Outcome = summary.Outcome,
                Flags = flags,
                Score = features.Score,
                Cold = cursor.Cold,
                PotionInventoryCreditHp = summary.PotionInventoryCreditHp,
                ActionCount = (ushort)Math.Min(count, ushort.MaxValue),
                Turn = (byte)Math.Clamp((int)summary.Turn, 0, byte.MaxValue),
                PlayerHp = summary.PlayerHp,
                PlayerMaxHpDelta = (short)Math.Clamp(Policy.InitialPlayerMaxHp - summary.PlayerMaxHp, short.MinValue, short.MaxValue),
                HpLost = summary.HpLost,
                EnemyHp = summary.RemainingEnemyHp,
                DeathSaveUseCount = summary.DeathSaveUseCount,
                DeathSaveHpRestored = (short)Math.Clamp(summary.DeathSaveHpRestored, 0, short.MaxValue),
                OutstandingStolen = (short)Math.Clamp(summary.OutstandingStolen, 0, short.MaxValue),
                GrowthHpCredit = (short)Math.Clamp(summary.GrowthHpCredit, short.MinValue, short.MaxValue),
                GrowthRewardCount = (ushort)Math.Clamp(summary.GrowthRewardCount, 0, ushort.MaxValue),
                RelicHpCredit = summary.RelicHpCredit,
                RelicHealingHpCredit = summary.RelicHealingHpCredit,
                RelicSatisfiedMask = summary.RelicSatisfiedMask,
                RelicSatisfiedPriority = summary.RelicSatisfiedPriority,
                RelicDistance = summary.RelicDistance,
                FeedCount = summary.FeedCount,
                AlchemizeCount = summary.AlchemizeCount,
                EmptyPotionSlots = summary.EmptyPotionSlots,
                PotionMask = cursor.PotionMask,
                PotionCount = cursor.Potions,
                PotionStrategicCost = cursor.PotionCost,
                OptionalPaidPotionCount = cursor.PaidPotions,
                ExplicitPotionCount = cursor.ExplicitPotions,
                AmbergrisCount = cursor.Ambergris,
            };
            return HotRouteQuality.Capture(in node, in Policy);
        }

        private bool PreservesQuality(in HotRouteKey repaired, in HotRouteKey baseline, int insertedCount)
        {
            if (!repaired.Won || !repaired.Survives || !HotPotionPolicy.SatisfiesHardConstraints(in repaired, in Policy)
                || repaired.ProjectedBattleHpLost > baseline.ProjectedBattleHpLost
                || repaired.RawPotionStrategicCost > baseline.RawPotionStrategicCost
                || repaired.NetPotionOpportunityCostCenti > baseline.NetPotionOpportunityCostCenti)
                return false;

            // Mandatory insertions incur no optional spend. Their action/count tie-breaks alone cannot block repair.
            HotRouteKey comparableRepair = repaired with
            {
                ProjectedBattlePotionCount = repaired.ProjectedBattlePotionCount - insertedCount,
                Score = 0,
            };
            HotRouteKey comparableBaseline = baseline with { Score = 0 };
            return HotRouteQuality.Compare(in comparableRepair, in comparableBaseline, in Policy) <= 0;
        }
    }

    private static bool IsGeneratedPotion(in CombatHotState state, HotAction action)
        => action.Kind == HotActionKind.UsePotion
            && (state.CombatGeneratedPotionMask & (1 << action.SlotOrHandIdx)) != 0;

    private static byte Increment(byte count, int delta = 1)
        => (byte)Math.Min(byte.MaxValue, count + delta);

    private static bool SameChoiceKindsAndDefinitions(HotChoiceSelection[] before, HotChoiceSelection[] after)
    {
        if (before.Length != after.Length)
            return false;
        for (int i = 0; i < before.Length; i++)
        {
            if (before[i].Kind != after[i].Kind || before[i].CardDefId != after[i].CardDefId)
                return false;
        }
        return true;
    }

    private static RustKernelActionTraceDto ToReplayTrace(
        PlanAction? action,
        int turn,
        IReadOnlyList<PlanCardChoice> choices)
    {
        RustKernelChoiceTraceDto[] translatedChoices = choices.Select(ToReplayChoice).ToArray();
        if (action == null)
        {
            return new RustKernelActionTraceDto(turn, "TurnSetup", "", 0, 0, "", -1, null, "", -1,
                translatedChoices, [], []);
        }
        uint? targetId = action.TargetCombatId is > 0 and < uint.MaxValue ? action.TargetCombatId : null;
        return new RustKernelActionTraceDto(action.Turn, action.Kind.ToString(), action.CardId,
            action.CardOccurrence, action.CardUpgradeLevel, action.CardEnchantmentId, action.TargetIndex,
            targetId, action.PotionId, action.PotionSlot, translatedChoices, [], [])
        {
            ReplayCardStateKey = action.CardStateKey,
            ReplayCardStateOccurrence = action.CardStateOccurrence,
        };
    }

    private static RustKernelChoiceTraceDto ToReplayChoice(PlanCardChoice choice)
        => new(choice.Timing.ToString(), choice.SourceId, choice.SourcePile.ToString(),
            choice.Cards.Select(card => new RustKernelChoiceCardTokenDto(
                card.CardId, card.UpgradeLevel, card.OptionOccurrence, card.SourceOccurrence)
                { ReplayStateKey = card.StateKey }).ToArray());
}
