using System.Diagnostics;

namespace CombatSolver.HotSearch;

/// <summary>
/// Receding-horizon rescue for a delivered death route. A beam search that ends on a death route is
/// incomplete, not a proof of loss: committing the route's first turn and searching again from that
/// later state is the MPC / chess-engine "search again each move" pattern. Only a route that dies
/// changes; a route that wins never reaches this code. The re-searches share the one solve ceiling the
/// first search ran under, and the stitched route is replayed and materialized from the original root,
/// so hosts and continuations see one ordinary route within the time they already allow.
/// </summary>
internal static partial class HotSearchCoordinator
{
    private static SolverResult RecedeOnDeathRoute(
        CombatRootSnapshot root,
        SolverDisplayNames displayNames,
        BattleDamageSnapshot battleDamage,
        SearchPolicySnapshot policy,
        CancellationToken cancellationToken,
        Action<SolverProgress>? progressCallback,
        SolverResult first,
        Stopwatch fightClock)
    {
        if (first.CombatEndedTurn.HasValue || !first.DeathTurn.HasValue)
            return first;

        long deadlineMs = (long)Math.Round(Math.Clamp(
            policy.MaxCombatSolveSeconds > 0d ? policy.MaxCombatSolveSeconds : SearchPolicySnapshot.DefaultMaxCombatSolveSeconds,
            SearchPolicySnapshot.MinMaxCombatSolveSeconds,
            SearchPolicySnapshot.MaxMaxCombatSolveSeconds) * 1000d);
        long nodes = first.TotalExpandedNodes;
        List<PlanAction> committed = [];
        SolverResult current = first;
        string stop = "no_step";
        int searches = 0;
        Console.Error.WriteLine($"[840-replan] start first_ms={fightClock.ElapsedMilliseconds} " +
            $"first_nodes={first.TotalExpandedNodes} first_actions={first.BestNode.Actions.Count} death_turn={first.DeathTurn} " +
            $"enemy_hp={first.Snapshot.EnemyHp} boundary={first.BoundaryReason} deadline_ms={deadlineMs}");
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<PlanAction> route = current.BestNode.Actions;
            int take = route.TakeWhile(action => action.Turn == route[0].Turn).Count();
            if (route.Count == 0 || take >= route.Count)
                break;
            long remainingMs = deadlineMs - fightClock.ElapsedMilliseconds;
            // The policy floor is one second, so a shorter re-search would overrun the ceiling.
            if (remainingMs < 1000)
            {
                stop = "budget";
                break;
            }
            committed.AddRange(route.Take(take));
            if (!HotRouteIncumbentReplay.TryAdvance(root, displayNames, battleDamage, policy, committed, cancellationToken,
                    out CombatRootSnapshot? advanced, out BattleDamageSnapshot advancedDamage))
            {
                stop = "advance_failed";
                break;
            }
            remainingMs = deadlineMs - fightClock.ElapsedMilliseconds;
            if (remainingMs < 1000)
            {
                stop = "budget";
                break;
            }
            SolverResult next = SolveRoot(advanced!, displayNames, advancedDamage,
                policy with
                {
                    MaxCombatSolveSeconds = remainingMs / 1000d,
                    BudgetOverrideMilliseconds = policy.BudgetOverrideMilliseconds is { } originalOverride
                        ? (int)Math.Min(remainingMs, originalOverride) : null,
                },
                cancellationToken, progressCallback, null, null);
            searches++;
            nodes += next.TotalExpandedNodes;
            Console.Error.WriteLine($"[840-replan] search={searches} committed={committed.Count} turn={advanced!.StartTurnNumber} " +
                $"hp={advanced.InitialPlayerHp} won={next.CombatEndedTurn.HasValue} death_turn={next.DeathTurn} " +
                $"enemy_hp={next.Snapshot.EnemyHp} nodes={next.TotalExpandedNodes} elapsed_ms={fightClock.ElapsedMilliseconds}");
            if (next.CombatEndedTurn.HasValue)
            {
                if (HotRouteIncumbentReplay.TryMaterializeRoute(root, displayNames, battleDamage, policy,
                        [.. committed, .. next.BestNode.Actions], cancellationToken, out SolverResult? stitched)
                    && stitched!.CombatEndedTurn.HasValue && stitched.Snapshot.PlayerHp == next.Snapshot.PlayerHp)
                {
                    StampAggregateTelemetry(stitched, nodes, first.TotalTransitionCount, first.TotalChoiceBranchesEvaluated,
                        first.TotalWorkerAllocatedBytes, first.TotalGen0Collections, first.TotalGen1Collections,
                        first.TotalGen2Collections, first.TotalGcPauseDuration, fightClock.Elapsed, passCount: 2,
                        first.EscalationStage, isPreliminary: false);
                    Console.Error.WriteLine($"[840-replan] rescued searches={searches} actions={stitched.BestNode.Actions.Count} " +
                        $"hp={stitched.Snapshot.PlayerHp} nodes={nodes} elapsed_ms={fightClock.ElapsedMilliseconds}");
                    return stitched;
                }
                stop = "stitch_failed";
                break;
            }
            if (!next.DeathTurn.HasValue)
            {
                stop = "incomplete";
                break;
            }
            current = next;
        }
        Console.Error.WriteLine($"[840-replan] kept_first stop={stop} searches={searches} nodes={nodes} elapsed_ms={fightClock.ElapsedMilliseconds}");
        return first;
    }
}
