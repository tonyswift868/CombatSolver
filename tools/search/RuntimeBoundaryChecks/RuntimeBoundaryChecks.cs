using System.Reflection;
using System.Text.Json;
using CombatSolver;

namespace OfflineSearchHarness;

internal static class RuntimeBoundaryChecks
{
    public static int Main(string[] args)
    {
        if (args is not ["reset" or "drift" or "fallback", var output])
            throw new ArgumentException("RuntimeBoundaryChecks reset|drift|fallback <output-dir>");

        var loop = new MainLoopContext();
        GameBootstrap.EnsureBootstrapped(loop, new HarnessOptions
        {
            Profile = "Low",
            BudgetMilliseconds = 1_000,
            ProductionBudget = true,
            OutputDirectory = output,
        });
        try
        {
            return args[0] == "reset" ? CheckGeneration(loop) : RuntimeRequestChecks.Run(loop, args[0]);
        }
        finally { ModRuntime.Session?.Dispose(); }
    }

    private static int CheckGeneration(MainLoopContext loop)
    {
        const BindingFlags fields = BindingFlags.Static | BindingFlags.NonPublic;
        var controllerGeneration = typeof(SolverController).GetField("_nextSearchGeneration", fields)!;
        var backend = typeof(InCombatSolverBackendState);
        var backendFloor = backend.GetField("_latestGeneration", fields)!;
        var activeGeneration = backend.GetField("_activeGeneration", fields)!;

        int previous = (int)controllerGeneration.GetValue(null)! + 1;
        controllerGeneration.SetValue(null, previous);
        InCombatSolverBackendState.BeginActiveRustKernel(previous, 1);
        long successCount = InCombatSolverBackendState.RustKernelSuccessCountForTesting;
        long fallbackCount = InCombatSolverBackendState.RustKernelFallbackCountForTesting;
        Log("previous_rust_active");

        for (int i = 1; i <= 2; i++)
        {
            SolverController.Reset($"generation-probe-{i}");
            loop.RunUntilCompleted(SolverController.LastCombatReferenceReleaseForTesting,
                TimeSpan.FromSeconds(4), $"reset {i}");
            Log($"reset_{i}");
        }

        int next = (int)controllerGeneration.GetValue(null)! + 1;
        controllerGeneration.SetValue(null, next);
        InCombatSolverBackendState.RecordFallback(previous, "late-rust", null);
        bool rejectedLate = InCombatSolverBackendState.LastFallbackCodeForTesting is null;
        InCombatSolverBackendState.BeginActiveRustKernel(next, 2);
        InCombatSolverBackendState.RecordRustKernelSuccess(previous, 1);
        InCombatSolverBackendState.ClearActive(previous);
        bool rustActive = InCombatSolverBackendState.ActiveBackendForTesting == InCombatBackendKind.RustKernel;
        Log("next_rust_after_late_callbacks");
        InCombatSolverBackendState.RecordFallback(next, "fixture-fallback", null);
        InCombatSolverBackendState.BeginActiveHotKernel(next, 2);
        bool hotActive = InCombatSolverBackendState.ActiveBackendForTesting == InCombatBackendKind.HotKernel;
        Log("next_hot_active");
        InCombatSolverBackendState.RecordHotKernelCompleted(next, 2);
        Log("next_hot_completed");

        return rejectedLate && rustActive && hotActive
            && InCombatSolverBackendState.LastUsedBackendForTesting == InCombatBackendKind.HotKernel
            && InCombatSolverBackendState.LastFallbackCodeForTesting == "fixture-fallback"
            && InCombatSolverBackendState.RustKernelSuccessCountForTesting == successCount
            && InCombatSolverBackendState.RustKernelFallbackCountForTesting == fallbackCount + 1 ? 0 : 1;

        void Log(string stage) => Console.WriteLine(JsonSerializer.Serialize(new
        {
            stage,
            controllerGeneration = controllerGeneration.GetValue(null),
            backendFloor = backendFloor.GetValue(null),
            activeGeneration = activeGeneration.GetValue(null),
            active = InCombatSolverBackendState.ActiveBackendForTesting.ToString(),
            completed = InCombatSolverBackendState.LastUsedBackendForTesting.ToString(),
            fallback = InCombatSolverBackendState.LastFallbackCodeForTesting,
            successes = InCombatSolverBackendState.RustKernelSuccessCountForTesting,
            fallbacks = InCombatSolverBackendState.RustKernelFallbackCountForTesting,
        }));
    }
}
