using System.Diagnostics;
using System.Reflection;
using CombatSolver;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;

namespace OfflineSearchHarness;

internal static class RustDeathFallbackCheck
{
    public static int Run(
        CombatState combat,
        CombatRootSnapshot root,
        SolverDisplayNames names,
        BattleDamageSnapshot damage,
        SearchPolicySnapshot policy,
        SolverResult death)
    {
        const int generation = 1;
        var snapshot = death.Snapshot;
        var route = death.BestNode.Actions;
        if (!snapshot.PlayerDead || route.Count == 0 || route.Any(action => action.Kind != PlanActionKind.EndTurn))
            throw new InvalidOperationException("The Rust fixture requires a lethal route with only EndTurn actions.");

        var terminal = new RustKernelTerminalSnapshotDto(
            PlayerDead: true,
            AllEnemiesDead: false,
            PlayerHp: snapshot.PlayerHp,
            PlayerMaxHp: snapshot.PlayerMaxHp,
            CumulativePlayerHpLost: snapshot.CumulativePlayerHpLost,
            RecoveredPlayerHp: Math.Max(0, snapshot.PlayerHp - root.HotRoot.RootState.Player.CurrentHp + snapshot.CumulativePlayerHpLost),
            ProjectedPlayerHp: snapshot.ProjectedPlayerHp,
            PlayerBlock: snapshot.PlayerBlock,
            EnemyHp: snapshot.EnemyHp,
            AliveEnemyCount: snapshot.AliveEnemyCount,
            Energy: snapshot.Energy,
            Stars: snapshot.Stars,
            HandCount: snapshot.HandCount,
            OutstandingStolenResource: snapshot.OutstandingStolenResource,
            Turn: snapshot.Turn,
            ShufflesCrossed: snapshot.ShufflesCrossed,
            PostCombatRelicHeal: 0,
            ProjectedBattleHpLost: damage.HpLostSoFar + snapshot.CumulativePlayerHpLost,
            CombatEndedTurn: null,
            DeathTurn: death.DeathTurn,
            OnlyDeathRoutes: true,
            Confidence: "DeathOnly",
            SearchBoundary: "None",
            HasRisk: false);
        var actions = route.Select(action => new RustKernelActionTraceDto(
            action.Turn, nameof(PlanActionKind.EndTurn), "", 0, 0, "", -1, null, "", -1, [], [], [])).ToArray();
        var result = new RustKernelResultDto(actions, [], terminal, [], death.ExpandedNodes, 0);
        if (!InCombatRustKernelResultMaterializer.TryMaterialize(
                root, names, damage, policy, result, 1, TimeSpan.Zero,
                out SolverResult? replayed, out string? replayFailure, out string? replayDetail)
            || replayed is not { OnlyDeathRoutesFound: true })
            throw new InvalidOperationException($"Invalid synthetic Rust route: {replayFailure} {replayDetail}");

        InCombatRustKernelBridge.RunInCombatHookForTesting = (_, _, _) => Task.FromResult(
            new RustKernelResponseDto(RustKernelAbi.Version, "Succeeded", null, null, null, result, null, 1, 0));
        var session = new SolverSearchSession(
            generation, combat, LiveCombatStamp.FromContinuation(root.ContinuationStamp), deployWhenReady: false);
        using var cancellation = session.Cancellation;
        try
        {
            var controller = typeof(SolverController);
            policy = policy with { MeasurePhasePerformance = false };
            var potions = InCombatRustKernelPolicyMapper.CaptureEffectivePotions(LocalContext.GetMe(combat)!);
            if (!InCombatRustKernelPolicyMapper.TryBuildPolicy(SolverSettings.Current, SolverSettings.Capture(),
                    policy, potions, damage.PotionsUsedSoFar, out var kernelPolicy, out int budgetMs, out string? unsupported))
                throw new InvalidOperationException($"Rust fixture policy ineligible: {unsupported}");

            var (liveState, priorHpLost) = InCombatLiveStateCapturer.Capture(combat, damage);
            var metadata = InCombatLiveStateCapturer.CaptureHostMetadata(combat);
            var preparedType = controller.GetNestedType("PreparedInCombatRustKernelSearch", BindingFlags.NonPublic)!;
            object prepared = Activator.CreateInstance(preparedType, liveState, priorHpLost, metadata, kernelPolicy, budgetMs)!;
            object?[] args = [generation, session, root, names, damage, policy, prepared, Stopwatch.StartNew(), cancellation.Token, null];
            const BindingFlags privateStatic = BindingFlags.NonPublic | BindingFlags.Static;
            bool accepted = (bool)controller.GetMethod("TrySolveWithRustKernel", privateStatic)!.Invoke(null, args)!;
            bool returnedResult = args[^1] is SolverResult;
            string? fallback = InCombatSolverBackendState.LastFallbackCodeForTesting;
            Console.WriteLine($"Rust death replay verified. accepted={accepted} result={returnedResult} fallback={fallback ?? "none"}");
            return !accepted && !returnedResult && fallback is not null ? 0 : 1;
        }
        finally
        {
            InCombatRustKernelBridge.ResetForTesting();
        }
    }
}
