using System.Reflection;
using System.Text.Json;
using CombatSolver;
using CombatSolver.HotKernel;
using CombatSolver.HotSearch;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Runs;

namespace OfflineSearchHarness;

internal static class SmokeCorpora
{
    internal static SolverResult SolveField(CombatRootSnapshot root, SolverDisplayNames names, BattleDamageSnapshot damage,
        SearchPolicySnapshot policy, SolverResult? archived)
    {
        if (archived is null || Environment.GetEnvironmentVariable("SMOKE559F_ARM") == "baseline")
            return HotSearchCoordinator.Solve(root, names, damage, policy, CancellationToken.None);

        var coordinator = typeof(HotSearchCoordinator);
        object?[] replayArgs = [root, names, damage, policy, archived, CancellationToken.None, null];
        bool accepted = (bool)IncumbentReplayMethod().Invoke(null, replayArgs)!;
        SolverResult? verified = ReplayedResult(replayArgs);
        SmokeSearch.Write("saved_candidate", new { accepted, archived_damage = archived.ProjectedBattleHpLost,
            verified_damage = verified?.ProjectedBattleHpLost, archived_actions = archived.BestNode.ActionCount,
            verified_actions = verified?.BestNode.ActionCount });
        MethodInfo solve = coordinator.GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Single(method => method.Name == "Solve" && method.GetParameters().Length == 8);
        return (SolverResult)solve.Invoke(null, [root, names, damage, policy, CancellationToken.None, null, null, new[] { archived }])!;
    }

    private static MethodInfo IncumbentReplayMethod() => typeof(HotSearchCoordinator).Assembly
        .GetType("CombatSolver.HotSearch.HotRouteIncumbentReplay", true)!
        .GetMethod("TryReplay", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;

    private static SolverResult? ReplayedResult(object?[] args) => (SolverResult?)args[^1]?.GetType().GetProperty("Result")!.GetValue(args[^1]);

    internal static SolverResult ReadKnownIncumbent(string path, CombatRootSnapshot root, SolverDisplayNames names,
        BattleDamageSnapshot damage, SearchPolicySnapshot restrictedPolicy)
    {
        var trace = JsonSerializer.Deserialize<RustKernelResponseDto>(File.ReadAllText(path), RustKernelAbi.JsonOptions)?.Result
            ?? throw new InvalidDataException("Missing actions for the known B-prime victory.");
        if (!InCombatRustKernelResultMaterializer.TryMaterialize(root, names, damage, restrictedPolicy, trace,
                1, TimeSpan.Zero, out SolverResult? result, out string? code, out string? detail)
            || result is not { CombatEndedTurn: not null, ProjectedBattleHpLost: 26 })
            throw new InvalidDataException($"Known B-prime victory no longer verifies: {code} {detail}");
        return result;
    }

    internal static void VerifyIncumbent(CombatRootSnapshot root, SolverDisplayNames names, BattleDamageSnapshot damage,
        SearchPolicySnapshot policy, SolverResult result)
    {
        if (Environment.GetEnvironmentVariable("SMOKE559F_ARM") == "baseline" || !result.CombatEndedTurn.HasValue)
            return;
        MethodInfo replay = IncumbentReplayMethod();
        object?[] arguments = [root, names, damage, policy, result, CancellationToken.None, null];
        bool accepted = (bool)replay.Invoke(null, arguments)!;
        SolverResult? replayed = ReplayedResult(arguments);
        bool equal = accepted && replayed is not null && replayed.ProjectedBattleHpLost == result.ProjectedBattleHpLost
            && replayed.CombatEndedTurn == result.CombatEndedTurn && replayed.BestNode.ActionCount == result.BestNode.ActionCount;
        SmokeSearch.Write("incumbent_replay", new { accepted, equal, setting = "same" });
        if (!equal)
            throw new InvalidOperationException("The reported winning route failed same-root incumbent replay.");

        foreach (PlanAction action in result.BestNode.Actions.Where(action => action.Kind == PlanActionKind.UsePotion).Take(1))
        {
            var retained = policy.PotionStrategy.Directives.Where(d => d.Slot != action.PotionSlot || d.PotionId != action.PotionId);
            PotionStrategySnapshot disabled = new(policy.PotionStrategy.DefaultPolicy,
                retained.Append(new(action.PotionSlot, action.PotionId, SolverPotionDirective.Disabled)))
                { Thresholds = policy.PotionStrategy.Thresholds };
            arguments[3] = policy with { PotionStrategy = disabled };
            arguments[^1] = null;
            bool acceptedWhenDisabled = (bool)replay.Invoke(null, arguments)!;
            SolverResult? repaired = ReplayedResult(arguments);
            bool valid = !acceptedWhenDisabled || repaired is not null && repaired.CombatEndedTurn.HasValue
                && !repaired.BestNode.Actions.Any(step => step.Kind == PlanActionKind.UsePotion
                    && step.PotionSlot == action.PotionSlot && step.PotionId == action.PotionId);
            SmokeSearch.Write("incumbent_replay", new { accepted = acceptedWhenDisabled, valid,
                setting = "used_slot_disabled", action.PotionSlot, action.PotionId });
            if (!valid)
                throw new InvalidOperationException("A route with a now-disabled potion was accepted without repairing its action list.");
        }
    }

    internal static void Deploy(MainLoopContext loop, CombatState combat, SolverResult result)
    {
        var player = LocalContext.GetMe(combat)!;
        var outcome = HotCombatOutcome.Ongoing;
        int index = 0;
        foreach (PlanAction step in result.BestNode.Actions)
        {
            if (outcome != HotCombatOutcome.Ongoing)
                throw new InvalidOperationException($"Route has another action after native terminal outcome at {index}.");
            var target = combat.GetCreature(step.TargetCombatId);
            var liveAction = step.Kind switch
            {
                PlanActionKind.PlayCard => RealCombatAction.PlayCard(
                    SolverController.FindCardForDeployment(player.PlayerCombatState!.Hand.Cards.ToList(), step), target),
                PlanActionKind.UsePotion => RealCombatAction.UsePotion(player.GetPotionAtSlotIndex(step.PotionSlot)
                    ?? throw new InvalidOperationException("Empty planned potion slot."), target),
                PlanActionKind.EndTurn => RealCombatAction.EndTurn(),
                _ => throw new InvalidOperationException($"Unexpected combat action {step.Kind}."),
            };
            PlanDrivenCardSelector selector = new(step.GetActionChoicesInExecutionOrder().Concat(step.TurnStartChoices ?? []).ToArray());
            using (RunManager.Instance.CardSelectorStack.PushSelector(player, selector))
                outcome = RealCombatDriver.RunRealCombatAction(loop, combat, liveAction, externalErrorProbe: () => selector.LastError);
            if (selector.LastError is { } error)
                throw error;
            SmokeSearch.Write("native_action", new { index = index++, step, hp = player.Creature.CurrentHp,
                damage = BattleDamageTracker.Observe(combat).HpLostSoFar, outcome = outcome.ToString() });
        }

        bool won = outcome == HotCombatOutcome.Victory;
        bool complete = outcome != HotCombatOutcome.Ongoing;
        SmokeSearch.Write("native_end", new
        {
            won, complete, actions = index, outcome = outcome.ToString(), hp = player.Creature.CurrentHp,
            damage = BattleDamageTracker.Observe(combat).HpLostSoFar,
        });
        bool expectedWin = result.CombatEndedTurn.HasValue;
        bool expectedComplete = expectedWin || result.DeathTurn.HasValue || result.BoundaryReason == SearchBoundaryReason.EventDefeat;
        if (won != expectedWin || complete != expectedComplete)
            throw new InvalidOperationException($"Projected victory/terminal {expectedWin}/{expectedComplete}, native {won}/{complete}.");
    }
}
