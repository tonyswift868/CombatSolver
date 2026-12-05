using System.Reflection;
using System.Text.Json;
using CombatSolver;
using CombatSolver.HotSearch;

if (args.Length != 3)
    throw new ArgumentException("Pass the MJ route directory, the matriarch route directory and a fresh scratch directory.");

Console.WriteLine(typeof(SolverResult).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);
IntentForecast forecast = new()
{
    Rounds = [],
    HasUnsupportedIntent = false,
    IsExactForModeledDamage = false,
    UnsupportedDetails = [],
    ApproximationDetails = [],
    MonsterAiCountersByRound = [],
};
CheckPreservation(args[0], "CA749129", "CB984093", forecast, args[2]);
CheckPreservation(args[1], "B8935EF8", "A992C25A", forecast, args[2]);

static void CheckPreservation(string directory, string firstPrefix, string secondPrefix, IntentForecast forecast, string scratch)
{
    string firstPath = Directory.GetFiles(directory, firstPrefix + "*.json").Single();
    string secondPath = Directory.GetFiles(directory, secondPrefix + "*.json").Single();
    SolverResult first = SolvedRouteCache.DeserializeRoute(File.ReadAllBytes(firstPath), forecast);
    SolverResult second = SolvedRouteCache.DeserializeRoute(File.ReadAllBytes(secondPath), forecast);
    Require(first.ComparisonRootState is not null && first.ComparisonRootState == second.ComparisonRootState,
        "fixture pair does not have the same saved continuation stamp");
    HotSearchPolicy policy = default;
    HotRouteKey firstKey = HotRouteQuality.FromSolverResult(first, in policy);
    HotRouteKey secondKey = HotRouteQuality.FromSolverResult(second, in policy);
    int comparison = HotRouteQuality.Compare(in firstKey, in secondKey, in policy);
    Require(comparison != 0, "fixture did not exercise the incumbent comparator");
    var (preferred, weaker, preferredKey, weakerKey) = comparison < 0
        ? (first, second, firstKey, secondKey) : (second, first, secondKey, firstKey);
    Require(!HotRouteQuality.IsBetter(in weakerKey, in preferredKey, in policy),
        "inferior route replaced the incumbent");

    PlanAction[] oldPotions = preferred.BestNode.Actions.Where(action => action.Kind == PlanActionKind.UsePotion).ToArray();
    Require(oldPotions.Length > 0 && preferredKey.PotionMask == 0, "fixture did not exercise loss of root potion mask");
    PlanAction chosen = oldPotions[0];
    string root = Path.Combine(scratch, firstPrefix);
    Require(!Directory.Exists(root), "cache scratch directory already exists");
    PotionStrategySnapshot force = new(SolverPotionPolicy.Smart,
        [new(chosen.PotionSlot, chosen.PotionId, SolverPotionDirective.Force)]);
    PotionStrategySnapshot disabled = new(SolverPotionPolicy.Smart,
        [new(chosen.PotionSlot, chosen.PotionId, SolverPotionDirective.Disabled)]);
    Require(force.Resolve(chosen.PotionSlot, chosen.PotionId) == SolverPotionDirective.Force
        && disabled.Resolve(chosen.PotionSlot, chosen.PotionId) == SolverPotionDirective.Disabled
        && disabled.Resolve(chosen.PotionSlot, "ANOTHER_POTION") == SolverPotionDirective.Smart,
        "directive must apply to the specific slot and potion identity");

    string oldPath = CaptureHashPath(root, preferred.ComparisonRootState!, [], reward: true);
    string forcePath = CaptureHashPath(root, preferred.ComparisonRootState!, force.Directives, reward: true);
    string newPath = CaptureHashPath(root, preferred.ComparisonRootState!, disabled.Directives, reward: true);
    string rewardOffPath = CaptureHashPath(root, preferred.ComparisonRootState!, [], reward: false);
    Require(new[] { oldPath, forcePath, newPath, rewardOffPath }.Distinct().Count() == 4,
        "a different directive or reward setting reused the same digest");
    SolvedRouteCache oldSetting = new(oldPath);
    SolvedRouteCache newSetting = new(newPath);
    oldSetting.StoreFirst(preferred);
    Require(newSetting.Read(forecast) is null, "new cache read the old route");
    SolverResult restored = oldSetting.Read(forecast) ?? throw new Exception("old setting failed to restore");
    Require(restored.WasRestoredFromCache && restored.BestNode.ActionCount == preferred.BestNode.ActionCount,
        "missing cache provenance or changed route");
    Require(newSetting.Read(forecast) is null, "reading candidate populated new setting cache");
#if ANYTIME_CANDIDATE
    CacheChecks.Run(preferred, weaker, forecast, root);
#endif

    Console.WriteLine(JsonSerializer.Serialize(new
    {
        fixture = firstPrefix,
        same_saved_stamp = true,
        preferred_loss = preferred.ProjectedBattleHpLost,
        weaker_loss = weaker.ProjectedBattleHpLost,
        preferred_value_centi = (long)preferredKey.NetPersistentHpDeltaCenti - preferredKey.NetPotionOpportunityCostCenti,
        weaker_value_centi = (long)weakerKey.NetPersistentHpDeltaCenti - weakerKey.NetPotionOpportunityCostCenti,
        weaker_replaces_incumbent = false,
        isolated_old_hit_new_miss = true,
        hash_serializer_and_digest_exercised = true, live_capture_exercised = false,
        serialized_key_root_potion_mask = preferredKey.PotionMask,
        saved_potions = oldPotions.Select(potion => new { potion.PotionSlot, potion.PotionId }),
    }));
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

static string CaptureHashPath(string directory, string stamp, IReadOnlyList<PotionSlotDirective> directives, bool reward)
{
    // Feed the same generated closure as Capture() without instantiating a live game.
    const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    Type cacheType = typeof(SolvedRouteCache);
    Type payloadType = cacheType.GetNestedType("CacheIdentityPayload", BindingFlags.NonPublic)!;
    ConstructorInfo constructor = payloadType.GetConstructors(flags)
        .Single(ctor => ctor.GetParameters().Any(parameter => parameter.Name == "StateText"));
    object?[] arguments = constructor.GetParameters().Select(parameter => parameter.Name switch
    {
        "Schema" => (object)2,
        "Solver" => cacheType.Module.ModuleVersionId,
        "StateText" => stamp,
        "Directives" => directives,
        "PredictPotionReward" => reward,
        _ => parameter.ParameterType.IsValueType ? Activator.CreateInstance(parameter.ParameterType) : null,
    }).ToArray();
    Type closure = cacheType.GetNestedTypes(BindingFlags.NonPublic)
        .Single(type => type.GetField("payload", flags)?.FieldType == payloadType);
    object closureInstance = Activator.CreateInstance(closure, nonPublic: true)!;
    closure.GetField("payload", flags)!.SetValue(closureInstance, constructor.Invoke(arguments));
    closure.GetField("cacheDirectory", flags)!.SetValue(closureInstance, directory);
    MethodInfo pathFactory = closure.GetMethods(flags)
        .Single(method => method.Name.StartsWith("<Capture>", StringComparison.Ordinal) && method.ReturnType == typeof(string));
    return (string)pathFactory.Invoke(closureInstance, null)!;
}
