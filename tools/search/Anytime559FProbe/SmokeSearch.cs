using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HarmonyLib;

internal static class SmokeSearch
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Stopwatch Clock = new();
    private static string output = null!;
    private static string arm = null!;
    private static object? options;
    private static int passCount;

    internal static void Install(Assembly solver)
    {
        output = Environment.GetEnvironmentVariable("SMOKE559F_DIR") ?? throw new InvalidOperationException("Missing smoke directory.");
        arm = Environment.GetEnvironmentVariable("SMOKE559F_ARM") ?? throw new InvalidOperationException("Missing smoke arm.");
        Type coordinator = solver.GetType("CombatSolver.HotSearch.HotSearchCoordinator", throwOnError: true)!;
        Type policy = solver.GetType("CombatSolver.SearchPolicySnapshot", throwOnError: true)!;
        PropertyInfo? property = policy.GetProperty("AnytimeOptions", Members);
        options = arm switch
        {
            "baseline" when property is null => null,
            "A" or "C" when property is not null => Activator.CreateInstance(property.PropertyType, Members, null,
                [5, 5, 30, arm == "C" ? 640 : null], null),
            _ => throw new InvalidOperationException($"Assembly {solver.Location} does not support the requested arm {arm}."),
        };
        var harmony = new Harmony("local.kristina.559f.smoke");
        MethodInfo solve = coordinator.GetMethods(Members).Where(m => m.Name == "Solve" && m.GetParameters().Length >= 7)
            .OrderByDescending(m => m.GetParameters().Length).First();
        harmony.Patch(solve, prefix: Hook(nameof(BeforeSolve)), postfix: Hook(nameof(AfterSolve)));
        harmony.Patch(coordinator.GetMethod("RunBeamPass", Members)!, prefix: Hook(nameof(BeforePass)), postfix: Hook(nameof(AfterPass)));
        Write("installed", new
        {
            arm, method = solve.ToString(), version = solver.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion,
            solver = solver.Location, sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(solver.Location))),
        });
    }

    private static HarmonyMethod Hook(string name) => new(typeof(SmokeSearch).GetMethod(name, Members)!);

    private static object? Value(object instance, string name) => instance.GetType().GetProperty(name, Members)!.GetValue(instance);

    internal static int NativeDamage(Assembly solver, object combat)
    {
        var tracker = solver.GetType("CombatSolver.BattleDamageTracker", throwOnError: true)!;
        return (int)Value(tracker.GetMethod("Observe", Members)!.Invoke(null, [combat])!, "HpLostSoFar")!;
    }

    private static void BeforeSolve(object __0, object __3)
    {
        passCount = 0;
        Type policy = __3.GetType();
        policy.GetProperty("AnytimeOptions", Members)?.SetValue(__3, options);
        if (Environment.GetEnvironmentVariable("SMOKE559F_EXPIRY") == "1")
            policy.GetProperty("BudgetOverrideMilliseconds", Members)!.SetValue(__3, 1);
        if (Environment.GetEnvironmentVariable("SMOKE559F_RETRY") == "1")
            policy.GetProperty("ExplicitSearchMaxExpandedNodes", Members)!.SetValue(__3, null);
        var property = policy.GetProperty("Diagnostics", Members)!;
        Action<string> info = message =>
        {
            if (message.StartsWith("SURVIVAL_", StringComparison.Ordinal)
                || message.StartsWith("HOT_HORIZON", StringComparison.Ordinal)
                || message.StartsWith("ANYTIME_", StringComparison.Ordinal)
                || message.Contains("559F", StringComparison.Ordinal))
                Write("diagnostic", new { message });
        };
        Action<string> debug = _ => { };
        property.SetValue(__3, Activator.CreateInstance(property.PropertyType, Members, null, [info, debug], null));
        policy.GetProperty("MeasurePhasePerformance", Members)!.SetValue(__3, true);
        string stamp = (string)Value(Value(__0, "LiveStamp")!, "StateText")!;
        object profile = Value(__3, "Profile")!;
        Clock.Restart();
        Write("solve_start", new
        {
            arm, root_sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp))),
            dop = Value(__3, "MaxDegreeOfParallelism"), beam = Value(profile, "BeamWidth"),
            nodes = Value(profile, "MaxExpandedNodes"), fixed_budget = Value(__3, "FixedBudget"),
            budget_ms = Value(__3, "BudgetOverrideMilliseconds"), max_seconds = Value(__3, "MaxCombatSolveSeconds"),
            potion = Value(__3, "PotionPolicy")!.ToString(), predict_potion_reward = Value(__3, "PredictPotionReward"),
        });
    }

    private static void BeforePass(int beamWidth, int maxNodesForPass, string phaseLabel, out int __state)
    {
        __state = ++passCount;
        Write("pass_start", new { pass = __state, width = beamWidth, node_limit = maxNodesForPass, phase = phaseLabel });
    }

    private static void AfterPass(int __state, object __result)
    {
        Write("pass_end", new
        {
            pass = __state, boundary = Value(__result, "BoundaryReason")!.ToString(),
            truncated = Value(__result, "Truncations")!.ToString(), won = Value(__result, "HasVictory"),
            exhausted = Value(__result, "WasLosslesslyExhausted"), turns = Value(__result, "SearchedTurns"),
        });
    }

    private static void AfterSolve(object __result)
    {
        var actions = (IEnumerable)Value(Value(__result, "BestNode")!, "Actions")!;
        Write("solve_end", new
        {
            passes = passCount, expanded = Value(__result, "TotalExpandedNodes"),
            boundary = Value(__result, "BoundaryReason")!.ToString(),
            won = Value(__result, "CombatEndedTurn") is not null,
            death_turn = Value(__result, "DeathTurn"),
            damage = Value(__result, "ProjectedBattleHpLost"),
            projected_hp = Value(Value(__result, "Snapshot")!, "ProjectedPlayerHp"),
            action_count = actions.Cast<object>().Count(),
        });
        Clock.Stop();
    }

    internal static void Write(string kind, object data) => File.AppendAllText(Path.Combine(output, "events.jsonl"),
        JsonSerializer.Serialize(new { kind, elapsed_ms = Clock.Elapsed.TotalMilliseconds, data }) + "\n");
}
