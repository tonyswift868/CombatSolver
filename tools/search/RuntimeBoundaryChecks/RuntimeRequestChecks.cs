using System.Reflection;
using System.Text.Json;
using CombatSolver;
using CombatSolver.HotSearch;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;

namespace OfflineSearchHarness;

internal static class RuntimeRequestChecks
{
    private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;

    internal static int Run(MainLoopContext loop, string mode)
    {
        SkipGodotCall(typeof(SolverDispatcher), nameof(SolverDispatcher.Ensure));
        SkipGodotCall(typeof(SolverOverlay), nameof(SolverOverlay.ShowSearching));
        SkipGodotCall(typeof(SolverOverlay), nameof(SolverOverlay.Show));
        SkipGodotCall(typeof(CombatBugReportExporter), nameof(CombatBugReportExporter.RecordCheckpoint));
        var combat = RealCombatDriver.StartCombat(loop, new CombatSetupSpec { Seed = "RUNTIME559" });
        var enemy = combat.Enemies.Single();
        enemy.SetCurrentHpInternal(5);
        SolverSettings.ApplyForTesting(SolverSettings.Current with
        {
            UseRustCombatKernel = mode == "fallback",
            MaxCombatSolveSeconds = 1,
            SearchTimeLimitSeconds = 1,
        });
        return mode == "drift" ? VerifyDrift(loop, combat) : VerifyFallback(loop, combat);
    }

    private static int VerifyDrift(MainLoopContext loop, CombatState combat)
    {
        var policy = CapturePolicy(combat);
        SolverResult accepted = HotSearchCoordinator.Solve(CombatRootSnapshot.Capture(combat),
            SolverDisplayNames.Capture(combat), BattleDamageTracker.Observe(combat), policy, CancellationToken.None);
        if (accepted.CombatEndedTurn is null || accepted.BestNode.Actions.Count == 0)
            throw new InvalidDataException("Drift fixture did not produce a winning route.");
        var previous = LiveCombatStamp.Capture(combat);
        combat.Enemies.Single().SetCurrentHpInternal(6);
        if (previous == LiveCombatStamp.Capture(combat))
            throw new InvalidDataException("Drift fixture left the live stamp unchanged.");

        var controller = (SolverCombatSession)typeof(SolverController)
            .GetField("_combat", PrivateStatic)!.GetValue(null)!;
        controller.State = combat;
        controller.LatestResult = accepted;
        controller.LatestStamp = previous;
        var drift = Request(loop, combat, SearchReason.DeploymentDrift);
        var afterDrift = SolverController.CaptureBugReportClassificationForExport();
        controller.LatestResult = accepted;
        controller.LatestStamp = previous;
        var manual = Request(loop, combat, SearchReason.Manual);
        var afterManual = SolverController.CaptureBugReportClassificationForExport();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            stage = "deployment_drift", drift = drift.ReplanCause.ToString(), manual = manual.ReplanCause.ToString(),
            deploymentDrift = afterDrift.DeploymentDriftReplans, manualAfterDrift = afterDrift.ManualDivergenceReplans,
            manualAfterManual = afterManual.ManualDivergenceReplans,
        }));
        return drift.ReplanCause == ReplanCause.DeploymentDrift && manual.ReplanCause == ReplanCause.ManualDivergence
            && afterDrift.DeploymentDriftReplans == 1 && afterDrift.ManualDivergenceReplans == 0
            && afterManual.ManualDivergenceReplans == 1 ? 0 : 1;
    }

    private static int VerifyFallback(MainLoopContext loop, CombatState combat)
    {
        GameBootstrap.Harmony.Patch(AccessTools.Method(typeof(InCombatRustKernelBridge), "TryReadLiveGameVersion"),
            prefix: new HarmonyMethod(typeof(RuntimeRequestChecks).GetMethod(nameof(UseFixtureVersion), PrivateStatic)!));
        SearchPolicySnapshot expected = CapturePolicy(combat);
        MethodInfo solve = typeof(HotSearchCoordinator).GetMethod(nameof(HotSearchCoordinator.Solve))!;
        MethodInfo observe = typeof(RuntimeRequestChecks).GetMethod(nameof(ObserveHotPolicy), PrivateStatic)!;
        GameBootstrap.Harmony.Patch(solve, prefix: new HarmonyMethod(observe));
        int rustRequests = 0;
        InCombatRustKernelBridge.RunInCombatHookForTesting = async (request, _, token) =>
        {
            Interlocked.Increment(ref rustRequests);
            await Task.Delay(Math.Min(700, request.SearchBudgetMilliseconds), token).ConfigureAwait(false);
            return new RustKernelResponseDto(RustKernelAbi.Version, "TimedOut", null, null,
                "fixture timeout", null, null, request.MaxDegreeOfParallelism, 700);
        };
        try
        {
            Request(loop, combat, SearchReason.Manual);
            var actual = _hotPolicy ?? throw new InvalidDataException("No policy reached the C# solver.");
            string? fallback = InCombatSolverBackendState.LastFallbackCodeForTesting;
            var hotBackend = InCombatSolverBackendState.LastUsedBackendForTesting;
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                stage = "rust_fallback", fallback, backend = hotBackend.ToString(),
                expected = BudgetView.From(expected), actual = BudgetView.From(actual), rustRequests,
            }));
            bool cancelOk = VerifyCancellation(loop, combat);
            bool corruptOk = VerifyCorruptLibrary(loop, combat, expected);
            return fallback == "rust_kernel_timeout" && hotBackend == InCombatBackendKind.HotKernel
                && BudgetView.From(actual) == BudgetView.From(expected) && rustRequests == 1
                && cancelOk && corruptOk ? 0 : 1;
        }
        finally
        {
            GameBootstrap.Harmony.Unpatch(solve, observe);
            InCombatRustKernelBridge.RunInCombatHookForTesting = null;
        }
    }

    private static bool VerifyCancellation(MainLoopContext loop, CombatState combat)
    {
        SkipGodotCall(typeof(SolverOverlay), nameof(SolverOverlay.ShowSearchStopped));
        _hotPolicy = null;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        InCombatRustKernelBridge.RunInCombatHookForTesting = async (_, _, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            throw new InvalidOperationException("The Rust request should have been canceled.");
        };
        long fallbacks = InCombatSolverBackendState.RustKernelFallbackCountForTesting;
        var session = StartRequest(combat, SearchReason.Manual);
        loop.RunUntilCompleted(started.Task, TimeSpan.FromSeconds(5), "Start cancelable Rust request");
        SolverController.StopSearchByUser(null!);
        try { loop.RunUntilCompleted(session.WorkerCompletion, TimeSpan.FromSeconds(5), "Cancel Rust request"); }
        catch (OperationCanceledException) { }
        bool enteredHot = _hotPolicy is not null;
        long fallbackDelta = InCombatSolverBackendState.RustKernelFallbackCountForTesting - fallbacks;
        var active = InCombatSolverBackendState.ActiveBackendForTesting;
        bool canceled = session.WorkerCompletion.IsCanceled;
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            stage = "rust_canceled", enteredHot, fallbackDelta, active = active.ToString(), canceled,
        }));
        return canceled && !enteredHot && fallbackDelta == 0 && active == InCombatBackendKind.None;
    }

    private static bool VerifyCorruptLibrary(MainLoopContext loop, CombatState combat, SearchPolicySnapshot expected)
    {
        InCombatRustKernelBridge.ResetForTesting();
        _hotPolicy = null;
        string scratch = Path.Combine(Path.GetTempPath(), "runtime-probe-corrupt");
        string kernel = Path.Combine(scratch, "rust-kernel");
        Directory.CreateDirectory(kernel);
        File.WriteAllText(Path.Combine(kernel, InCombatRustKernelBridge.NativeLibraryFileName), "invalid fixture DLL");
        InCombatRustKernelBridge.ModDirectoryOverrideForTesting = scratch;
        try
        {
            Request(loop, combat, SearchReason.Manual);
            string? fallback = InCombatSolverBackendState.LastFallbackCodeForTesting;
            bool fullBudget = _hotPolicy is { } actual && BudgetView.From(actual) == BudgetView.From(expected);
            bool isCorrupt = InCombatRustKernelBridge.IsCorrupt;
            Console.WriteLine(JsonSerializer.Serialize(new { stage = "rust_corrupt", fallback, fullBudget, isCorrupt }));
            return fallback == "rust_kernel_corrupt" && fullBudget && isCorrupt;
        }
        finally
        {
            InCombatRustKernelBridge.ModDirectoryOverrideForTesting = null;
            InCombatRustKernelBridge.ResetForTesting();
        }
    }

    private static SolverSearchSession Request(MainLoopContext loop, CombatState combat, SearchReason reason)
    {
        var session = StartRequest(combat, reason);
        loop.RunUntilCompleted(session.WorkerCompletion, TimeSpan.FromSeconds(20), $"Runtime request {reason}");
        ((Task<SolverResult>)session.WorkerCompletion).Result.AssertCompleteTurnOutcomes();
        return session;
    }

    private static SolverSearchSession StartRequest(CombatState combat, SearchReason reason)
    {
        SolverController.RequestSearch(null!, combat, reason);
        return (SolverSearchSession?)typeof(SolverController).GetField("_search", PrivateStatic)!.GetValue(null)
            ?? throw new InvalidDataException($"Request {reason} did not reach the worker.");
    }

    private static SearchPolicySnapshot CapturePolicy(CombatState combat)
        => SolverController.CaptureSearchPolicy(SolverSettings.Capture(), combat, includeTurnSetup: false, theftPolicy: null);

    private sealed record BudgetView(int? BudgetOverrideMilliseconds, double MaxCombatSolveSeconds,
        bool FixedBudget, bool AdaptiveEscalationEnabled, SolverSearchProfile Profile)
    {
        internal static BudgetView From(SearchPolicySnapshot policy) => new(policy.BudgetOverrideMilliseconds,
            policy.MaxCombatSolveSeconds, policy.FixedBudget, policy.AdaptiveEscalationEnabled, policy.Profile);
    }

    private static SearchPolicySnapshot? _hotPolicy;
    private static void ObserveHotPolicy(SearchPolicySnapshot __3) => _hotPolicy = __3;

    private static void SkipGodotCall(Type type, string method)
        => GameBootstrap.Harmony.Patch(AccessTools.Method(type, method), prefix:
            new HarmonyMethod(typeof(RuntimeRequestChecks).GetMethod(nameof(Skip), PrivateStatic)!));

    private static bool Skip() => false;

    private static bool UseFixtureVersion(ref string __result)
    {
        __result = RustKernelAbi.SupportedGameVersion;
        return false;
    }
}
