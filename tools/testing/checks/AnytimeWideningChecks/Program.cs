using System.Reflection;
using System.Text.Json;

if (args.Length != 2)
    throw new ArgumentException("Expected solver DLL and widening-plan.json.");
using JsonDocument vectors = JsonDocument.Parse(File.ReadAllBytes(args[1]));
Assembly code = Assembly.LoadFrom(Path.GetFullPath(args[0]));
Type options = RequireType("CombatSolver.SearchWideningOptions");
Type rounds = RequireType("CombatSolver.HotSearch.AnytimeWideningRounds");
int checkedVectors = 0;
foreach (JsonElement budget in vectors.RootElement.GetProperty("budgets").EnumerateArray())
{
    var config = Activator.CreateInstance(options, [budget.GetProperty("normal").GetInt32(),
        budget.GetProperty("elite").GetInt32(), budget.GetProperty("boss").GetInt32(), null])!;
    long allowed = (long)options.GetMethod("MainBudgetMilliseconds")!.Invoke(config,
        [budget.GetProperty("bossEncounter").GetBoolean(), budget.GetProperty("eliteEncounter").GetBoolean(),
        budget.GetProperty("hardMs").GetInt64(), budget.GetProperty("baselineMs").GetInt64()])!;
    Expect(allowed == budget.GetProperty("expectedMs").GetInt64(), budget);
}
foreach (JsonElement scenario in vectors.RootElement.GetProperty("rounds").EnumerateArray())
{
    object state = Activator.CreateInstance(rounds)!;
    MethodInfo observe = rounds.GetMethod("Observe")!;
    foreach (JsonElement step in scenario.GetProperty("steps").EnumerateArray())
    {
        bool stop = (bool)observe.Invoke(state, [
            step.GetProperty("complete").GetBoolean(), step.GetProperty("improved").GetBoolean()
        ])!;
        Expect(stop == step.GetProperty("stop").GetBoolean(), step);
    }
}
const BindingFlags StaticRules = BindingFlags.Static | BindingFlags.NonPublic;
foreach (JsonElement vector in vectors.RootElement.GetProperty("stopAndRecovery").EnumerateArray())
{
    int paidPotions = vector.TryGetProperty("paidPotions", out JsonElement paid) ? paid.GetInt32() : 0;
    bool zero = (bool)rounds.GetMethod("IsZeroLossWin", StaticRules)!.Invoke(null,
        [vector.GetProperty("alreadyLost").GetInt32(), vector.GetProperty("projectedLost").GetInt32(),
        vector.GetProperty("qualifiedWin").GetBoolean(), paidPotions])!;
    string? stop = (string?)rounds.GetMethod("ChooseMainStop", StaticRules)!.Invoke(null,
        [zero, vector.GetProperty("plateau").GetBoolean(), vector.GetProperty("expired").GetBoolean()]);
    bool rescue = (bool)rounds.GetMethod("CanEnterSurvival", StaticRules)!.Invoke(null,
        [vector.GetProperty("win").GetBoolean(), vector.GetProperty("proof").GetBoolean(),
        100L, 1000, vector.GetProperty("elapsedMs").GetInt64(), 88_000L])!;
    Expect(stop == vector.GetProperty("stop").GetString() && rescue == vector.GetProperty("rescue").GetBoolean(), vector);
}
Console.WriteLine($"559F passed {checkedVectors} policy observations.");

Type RequireType(string name)
    => code.GetType(name) ?? throw new InvalidOperationException($"559F contract missing: {name}");

void Expect(bool matched, JsonElement vector)
{
    if (!matched)
        throw new InvalidOperationException(vector.GetRawText());
    checkedVectors++;
}
