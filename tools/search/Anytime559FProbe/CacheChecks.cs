using System.Reflection;
using CombatSolver;
using CombatSolver.HotKernel;

internal static class CacheChecks
{
    internal static void Run(SolverResult preferred, SolverResult weaker, IntentForecast forecast, string scratch)
    {
        string directory = Path.Combine(scratch, "hot-kernel");
        string stamp = preferred.ComparisonRootState!;
        SolvedRouteCache Cache(
            PotionSlotDirective[]? directives = null,
            SearchWideningOptions? widening = null,
            PotionRewardOutlook reward = default,
            byte nativeByte = 1,
            int hpLost = 0,
            string? dominion = null,
            Guid? game = null)
            => CreateCache(directory, stamp, directives ?? [], widening ?? new(), reward, nativeByte, hpLost, dominion, game);

        PlanAction use = preferred.BestNode.Actions.First(action => action.Kind == PlanActionKind.UsePotion);
        SolvedRouteCache smart = Cache();
        SolvedRouteCache forced = Cache(directives: [new(use.PotionSlot, use.PotionId, SolverPotionDirective.Force)]);
        SolvedRouteCache disabled = Cache(directives: [new(use.PotionSlot, use.PotionId, SolverPotionDirective.Disabled)]);
        SolvedRouteCache widened = Cache(widening: new(NormalSeconds: 6));
        SolvedRouteCache rewardEnabled = Cache(reward: new PotionRewardOutlook(0.5f, true, false) { Enabled = true });
        SolvedRouteCache[] settingVariants = [smart, forced, disabled, widened, rewardEnabled];
        Require(settingVariants.Select(cache => cache.Path).Distinct().Count() == settingVariants.Length,
            "different settings must receive different precise cache keys");
        string root = smart.CombatRootIdentity!.Value;
        Require(settingVariants.All(cache => cache.CombatRootIdentity!.Value == root),
            "settings must preserve the combat root key");
        SolvedRouteCache[] rootVariants = [Cache(nativeByte: 2), Cache(hpLost: 1), Cache(dominion: "test"), Cache(game: Guid.Empty)];
        Require(rootVariants.All(cache => cache.CombatRootIdentity!.Value != root && cache.Path != smart.Path),
            "a change to native state, damage, combat rules, or game source must invalidate both keys");

        SolverCombatSession session = new();
        session.RememberHotKernelWinner(root, smart.Path, weaker);
        session.RememberHotKernelWinner(root, forced.Path, preferred);
        SolverResult[] observed = session.GetHotKernelIncumbents(root);
        Require(observed.ToHashSet().SetEquals([weaker, preferred]),
            "the current combat must offer every same-root setting winner");
        Require(session.GetHotKernelIncumbents(rootVariants[0].CombatRootIdentity!.Value).Length == 0
                && new SolverCombatSession().GetHotKernelIncumbents(root).Length == 0,
            "a different root or combat lifetime must have no incumbents");
        session.RememberHotKernelWinner(root, smart.Path, preferred);
        Require(session.GetHotKernelIncumbents(root).ToHashSet().SetEquals([preferred])
                && observed.ToHashSet().SetEquals([weaker, preferred]),
            "a later verified winner must replace its previous entry without mutating a reader's snapshot");

        smart.StoreFirst(weaker);
        Require(forced.Read(forecast) is null, "a different precise key must start empty");
        Action commit = smart.PrepareVerifiedWrite(preferred) ?? throw new InvalidOperationException("Missing write");
        Require(smart.PrepareVerifiedWrite(preferred.CloneAsPreliminary(escalationStage: 1)) is null,
            "a preliminary route must be ineligible to write");
        SolverResult beforeCommit = smart.Read(forecast) ?? throw new InvalidOperationException("Missing existing line");
        Require(Equivalent(beforeCommit, weaker), "preparing a worker result must leave the previous disk value intact");
        Require(smart.PrepareVerifiedWrite(beforeCommit) is null, "restoring an exact cached route must not rewrite it");
        beforeCommit.WasRestoredFromCache = false;
        beforeCommit.ResultScope = SolverResultScope.RouteAdoption;
        Require(smart.PrepareVerifiedWrite(beforeCommit) is null, "an adopted partial search must be ineligible to write");
        commit();
        Require(Equivalent(smart.Read(forecast), preferred), "accepting a better route must replace the earlier cache line");
        Require(forced.Read(forecast) is null, "accepting the route must populate only the active precise key");
        Console.WriteLine($"CACHE_CHECKS_PASS exact_keys={settingVariants.Length} root_invalidators={rootVariants.Length} session_scoped=true write_requires_commit=true");
    }

    private static bool Equivalent(SolverResult? restored, SolverResult expected)
        => restored is { WasRestoredFromCache: true }
           && restored.ProjectedBattleHpLost == expected.ProjectedBattleHpLost
           && restored.ComparisonQuality == expected.ComparisonQuality
           && restored.BestNode.Actions.Select(PlanActionKeyHelper.BuildCycleActionKey)
               .SequenceEqual(expected.BestNode.Actions.Select(PlanActionKeyHelper.BuildCycleActionKey));

    private static SolvedRouteCache CreateCache(
        string directory,
        string stamp,
        PotionSlotDirective[] directives,
        SearchWideningOptions widening,
        PotionRewardOutlook reward,
        byte nativeByte,
        int hpLost,
        string? dominion,
        Guid? game)
    {
        // Use the production key factory with controlled values and no Godot combat process.
        const BindingFlags privateStatic = BindingFlags.NonPublic | BindingFlags.Static;
        Type cacheType = typeof(SolvedRouteCache);
        MethodInfo factory = cacheType.GetMethod("CreateHotKernelCache", privateStatic)!;
        Type payloadType = factory.GetParameters()[0].ParameterType;
        ConstructorInfo constructor = payloadType.GetConstructors().Single();
        object?[] arguments = constructor.GetParameters().Select(parameter => parameter.Name switch
        {
            "Schema" => (object)2,
            "Solver" => cacheType.Module.ModuleVersionId,
            "Game" => game ?? cacheType.Module.ModuleVersionId,
            "Rules" => new HotCombatRulesSnapshot(default, 0, 0, dominion),
            "Native" => new[] { nativeByte },
            "StateText" => stamp,
            "damage" => new BattleDamageSnapshot(hpLost, 0, 0, []),
            "Directives" => directives,
            _ => parameter.ParameterType.IsValueType ? Activator.CreateInstance(parameter.ParameterType) : null,
        }).ToArray();
        return (SolvedRouteCache)factory.Invoke(null,
            [constructor.Invoke(arguments), directory, widening, reward, false, false])!;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
