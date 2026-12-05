using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using CombatSolver.HotKernel;
using CombatSolver.HotSearch;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

/// <summary>Persists value-only plans independently of a live combat's lifetime.</summary>
internal sealed class SolvedRouteCache
{
    private const int MaximumEntries = 64;
    private const int IdentityVersion = 2;
    private const int HotKernelIdentityVersion = 3;
    private readonly Lazy<string> _path;

    internal SolvedRouteCache(string path)
    {
        _path = new Lazy<string>(path);
    }

    private SolvedRouteCache(Func<string> pathFactory)
    {
        _path = new Lazy<string>(pathFactory, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public string Path => _path.Value;
    public Lazy<string>? CombatRootIdentity { get; private init; }
    private CacheRoot? HotKernelRoot { get; init; }

    private sealed record ModIdentity(
        string? Id,
        string? Version,
        ModLoadState state,
        Guid[] Assemblies);

    // Preserve the native state present before a turn-start choice opens.
    private sealed record CacheRoot(
        Guid Solver, Guid Game, ModIdentity[] Mods, string Seed, int Act, int Floor,
        int Ascension, HotCombatRulesSnapshot Rules, string? Encounter, string[] Modifiers,
        byte[] Native, string StateText, BattleDamageSnapshot Damage);

    private sealed record CacheIdentityPayload(
        int Schema,
        Guid Solver,
        Guid Game,
        ModIdentity[] Mods,
        string Seed,
        int CurrentActIndex,
        int TotalFloor,
        int AscensionLevel,
        HotCombatRulesSnapshot Rules,
        string? Encounter,
        string[] Modifiers,
        byte[] Native,
        string StateText,
        BattleDamageSnapshot damage,
        SolverSearchProfile Profile,
        SolverPotionPolicy PotionPolicy,
        IReadOnlyList<PotionSlotDirective> Directives,
        IReadOnlyList<KeyValuePair<string, int>> PotionThresholdOverrides,
        GrowthValues GrowthBudgets,
        IReadOnlyList<RelicCounterTarget> RelicTargets,
        bool Act3BossStrategy,
        int? BrightestFlameMaxHpLossLimit,
        GrowthOpportunityTargets GrowthOpportunityTargets,
        bool IgnoreLongTermRewards,
        bool IncludeTurnSetup,
        SolverTheftPolicy? TheftPolicy,
        BossHpStrategy ActTransitionBossHpStrategy,
        BossHpStrategy FinalBossHpStrategy,
        int AcceptableBattleHpLoss,
        bool StopAtAcceptableBattleHpLoss,
        bool PredictPotionReward,
        int TranspositionPruningDisabledMask,
        bool FixedBudget,
        int? BudgetOverrideMilliseconds,
        int? ExplicitSearchMaxExpandedNodes,
        double MaxCombatSolveSeconds,
        bool AdaptiveEscalationEnabled,
        bool EnableTurnBoundaryRollouts,
        int TranspositionEntryLimit,
        int MaxDegreeOfParallelism,
        bool DetailedDiagnostics);

    private sealed record HotKernelIdentityPayload(
        int Schema,
        string Kernel,
        CacheIdentityPayload Configuration,
        SearchWideningOptions? Widening,
        PotionRewardOutlook PotionReward,
        bool VerifyIncrementalSearch,
        bool MeasurePhasePerformance);

    internal static void WarmUpSerializer()
    {
        CacheIdentityPayload dummy = new(
            Schema: IdentityVersion,
            Solver: typeof(SolvedRouteCache).Module.ModuleVersionId,
            Game: typeof(CombatState).Module.ModuleVersionId,
            Mods: Array.Empty<ModIdentity>(),
            Seed: string.Empty,
            CurrentActIndex: 0,
            TotalFloor: 0,
            AscensionLevel: 0,
            Rules: new HotCombatRulesSnapshot(default, 0, 0, null),
            Encounter: null,
            Modifiers: Array.Empty<string>(),
            Native: Array.Empty<byte>(),
            StateText: string.Empty,
            damage: new BattleDamageSnapshot(0, 0, 0, Array.Empty<string>(), 0),
            Profile: SolverSearchProfile.Default,
            PotionPolicy: SolverPotionPolicy.Smart,
            Directives: Array.Empty<PotionSlotDirective>(),
            PotionThresholdOverrides: Array.Empty<KeyValuePair<string, int>>(),
            GrowthBudgets: default,
            RelicTargets: Array.Empty<RelicCounterTarget>(),
            Act3BossStrategy: false,
            BrightestFlameMaxHpLossLimit: null,
            GrowthOpportunityTargets: GrowthOpportunityTargets.Empty,
            IgnoreLongTermRewards: false,
            IncludeTurnSetup: false,
            TheftPolicy: null,
            ActTransitionBossHpStrategy: BossHpStrategy.ProgressionFirst,
            FinalBossHpStrategy: BossHpStrategy.ProgressionFirst,
            AcceptableBattleHpLoss: 0,
            StopAtAcceptableBattleHpLoss: true,
            PredictPotionReward: false,
            TranspositionPruningDisabledMask: 0,
            FixedBudget: false,
            BudgetOverrideMilliseconds: null,
            ExplicitSearchMaxExpandedNodes: null,
            MaxCombatSolveSeconds: SearchPolicySnapshot.DefaultMaxCombatSolveSeconds,
            AdaptiveEscalationEnabled: true,
            EnableTurnBoundaryRollouts: true,
            TranspositionEntryLimit: SearchPolicySnapshot.DefaultTranspositionEntryLimit,
            MaxDegreeOfParallelism: SolverWeights.DefaultSearchMaxDegreeOfParallelism,
            DetailedDiagnostics: false);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(dummy);
        _ = SHA256.HashData(bytes);
    }

    public static SolvedRouteCache Capture(
        CombatState state,
        CombatRootSnapshot root,
        SearchPolicySnapshot policy,
        BattleDamageSnapshot damage)
        => Capture(CaptureIdentity(CaptureRoot(state, root, damage), policy), CacheDirectory(IdentityVersion));

    internal static (SolvedRouteCache HotKernel, SolvedRouteCache? Rust) CaptureInCombat(
        CombatState state,
        CombatRootSnapshot root,
        SearchPolicySnapshot policy,
        BattleDamageSnapshot damage,
        bool prepareRustCache)
    {
        CacheRoot capturedRoot = CaptureRoot(state, root, damage);
        SolvedRouteCache hotKernel = CreateHotKernelCache(capturedRoot, root.PotionRewardOutlook, policy);
        return (hotKernel, prepareRustCache ? Capture(CaptureIdentity(capturedRoot, policy), CacheDirectory(IdentityVersion)) : null);
    }

    internal SolvedRouteCache WithHotKernelPolicy(CombatRootSnapshot root, SearchPolicySnapshot policy)
        => CreateHotKernelCache(HotKernelRoot ?? throw new InvalidOperationException("Missing captured combat cache root."),
            root.PotionRewardOutlook, policy);

    private static SolvedRouteCache CreateHotKernelCache(
        CacheRoot root,
        PotionRewardOutlook potionReward,
        SearchPolicySnapshot policy)
    {
        string directory = CacheDirectory(HotKernelIdentityVersion);
        CacheIdentityPayload capture = CaptureIdentity(root, policy);
        HotKernelIdentityPayload configuration = new(
            HotKernelIdentityVersion, "CSharpHotKernel", capture, policy.AnytimeOptions,
            potionReward, policy.VerifyIncrementalSearch, policy.MeasurePhasePerformance);
        return new SolvedRouteCache(() => System.IO.Path.Combine(directory, Digest(configuration) + ".json"))
        {
            HotKernelRoot = root,
            CombatRootIdentity = new(() => Digest(new
            {
                Schema = HotKernelIdentityVersion,
                capture.Solver,
                capture.Game,
                capture.Mods,
                capture.Seed,
                capture.CurrentActIndex,
                capture.TotalFloor,
                capture.AscensionLevel,
                capture.Rules,
                capture.Encounter,
                capture.Modifiers,
                capture.Native,
                capture.StateText,
                capture.damage,
            })),
        };
    }

    private static string CacheDirectory(int version) => System.IO.Path.Combine(
        ProjectSettings.GlobalizePath("user://combat-solver-routes"), $"v{version}");

    private static string Digest<T>(T payload) => Convert.ToHexString(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(payload)));

    private static SolvedRouteCache Capture(CacheIdentityPayload payload, string cacheDirectory)
        => new(() => System.IO.Path.Combine(cacheDirectory, Digest(payload) + ".json"));

    private static CacheRoot CaptureRoot(
        CombatState state,
        CombatRootSnapshot root,
        BattleDamageSnapshot damage)
    {
        PacketWriter writer = new() { WarnOnGrow = false };
        NetFullCombatState native = NetFullCombatState.FromRun(state.RunState, justFinishedAction: null);
        // These network sequencing counters change on reload without changing combat.
        native.nextChoiceIds.Clear();
        native.nextRewardIds.Clear();
        native.Serialize(writer);
        foreach (var player in state.Players)
            NetFullCombatState.CombatPileState.From(player.Deck).Serialize(writer);
        writer.ZeroByteRemainder();

        // Freeze all live-state and Godot-API fields on the main thread, then defer
        // JSON serialization + SHA256 hashing until Path is first read on the worker thread.
        return new CacheRoot(
            Solver: typeof(SolvedRouteCache).Module.ModuleVersionId,
            Game: typeof(CombatState).Module.ModuleVersionId,
            Mods: ModManager.Mods.Select(mod => new ModIdentity(
                mod.manifest?.id,
                mod.version?.ToString(),
                mod.state,
                mod.assemblies.Select(assembly => assembly.ManifestModule.ModuleVersionId).ToArray())).ToArray(),
            Seed: state.RunState.Rng.StringSeed,
            Act: state.RunState.CurrentActIndex,
            Floor: state.RunState.TotalFloor,
            Ascension: state.RunState.AscensionLevel,
            Rules: root.Rules,
            Encounter: state.Encounter?.Id.Entry,
            Modifiers: state.Modifiers.Select(modifier => modifier.Id.Entry).ToArray(),
            Native: writer.Buffer.AsSpan(0, writer.BytePosition).ToArray(),
            StateText: root.ContinuationStamp.StateText,
            Damage: damage);
    }

    private static CacheIdentityPayload CaptureIdentity(CacheRoot root, SearchPolicySnapshot policy)
        => new(
            Schema: IdentityVersion,
            Solver: root.Solver,
            Game: root.Game,
            Mods: root.Mods,
            Seed: root.Seed,
            CurrentActIndex: root.Act,
            TotalFloor: root.Floor,
            AscensionLevel: root.Ascension,
            Rules: root.Rules,
            Encounter: root.Encounter,
            Modifiers: root.Modifiers,
            Native: root.Native,
            StateText: root.StateText,
            damage: root.Damage,
            Profile: policy.Profile,
            PotionPolicy: policy.PotionPolicy,
            Directives: policy.PotionStrategy.Directives,
            PotionThresholdOverrides: policy.PotionStrategy.Thresholds.Overrides,
            GrowthBudgets: policy.GrowthBudgets,
            RelicTargets: policy.RelicTargets,
            Act3BossStrategy: policy.Act3BossStrategy,
            BrightestFlameMaxHpLossLimit: policy.BrightestFlameMaxHpLossLimit,
            GrowthOpportunityTargets: policy.GrowthOpportunityTargets,
            IgnoreLongTermRewards: policy.IgnoreLongTermRewards,
            IncludeTurnSetup: policy.IncludeTurnSetup,
            TheftPolicy: policy.TheftPolicy,
            ActTransitionBossHpStrategy: policy.ActTransitionBossHpStrategy,
            FinalBossHpStrategy: policy.FinalBossHpStrategy,
            AcceptableBattleHpLoss: policy.AcceptableBattleHpLoss,
            StopAtAcceptableBattleHpLoss: policy.StopAtAcceptableBattleHpLoss,
            PredictPotionReward: policy.PredictPotionReward,
            TranspositionPruningDisabledMask: policy.TranspositionPruningDisabledMask,
            FixedBudget: policy.FixedBudget,
            BudgetOverrideMilliseconds: policy.BudgetOverrideMilliseconds,
            ExplicitSearchMaxExpandedNodes: policy.ExplicitSearchMaxExpandedNodes,
            MaxCombatSolveSeconds: policy.MaxCombatSolveSeconds,
            AdaptiveEscalationEnabled: policy.AdaptiveEscalationEnabled,
            EnableTurnBoundaryRollouts: policy.EnableTurnBoundaryRollouts,
            TranspositionEntryLimit: policy.TranspositionEntryLimit,
            MaxDegreeOfParallelism: policy.MaxDegreeOfParallelism,
            DetailedDiagnostics: policy.DetailedDiagnostics);

    internal SolverResult? ReadHotKernelRoute(CombatRootSnapshot root, SolverDisplayNames names,
        BattleDamageSnapshot damage, SearchPolicySnapshot policy, CancellationToken token,
        bool allowExactRestore, ref SolverResult[] incumbents)
    {
        if (Read(root.Forecast) is not { } cached)
            return null;

        token.ThrowIfCancellationRequested();
        if (!allowExactRestore || incumbents.Length != 0)
        {
            incumbents = [.. incumbents, cached];
            return null;
        }
        if (!HotRouteIncumbentReplay.TryReplay(root, names, damage, policy, cached, token, out HotRouteIncumbent? verified)
            || verified is null)
            return null;

        verified.Result.WasRestoredFromCache = true;
        return verified.Result;
    }

    // 缓存是可选功能：读不出来按未命中处理，坏文件改名留作诊断，搜索照常进行。
    public SolverResult? Read(IntentForecast currentForecast)
        => AncillaryWork.Try("READ_FAILED", () => ReadCore(currentForecast), Log);

    private SolverResult? ReadCore(IntentForecast currentForecast)
    {
        if (!File.Exists(Path))
            return null;
        try
        {
            using FileStream stream = File.OpenRead(Path);
            SolverResult result = JsonSerializer.Deserialize<SolverResult>(stream, Options(currentForecast))
                ?? throw new InvalidDataException($"Empty solved route: {Path}");
            if (!result.TryValidateTurnOutcomes(out string? failure))
            {
                Log($"INCOMPLETE_TURN_OUTCOMES path={Path} reason={failure}");
                return null;
            }
            result.WasRestoredFromCache = true;
            return result;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or NotSupportedException)
        {
            // 只隔离内容损坏的文件；被占用、无权限等 IO 失败下次可能恢复，不动原文件。
            AncillaryWork.Run("QUARANTINE_FAILED", () => File.Move(Path, Path + QuarantineSuffix, overwrite: true), Log);
            throw;
        }
    }

    internal static byte[] SerializeRoute(SolverResult result)
    {
        result.AssertCompleteTurnOutcomes();
        return JsonSerializer.SerializeToUtf8Bytes(result, Options(result.Forecast));
    }

    internal static SolverResult DeserializeRoute(ReadOnlySpan<byte> bytes, IntentForecast currentForecast)
    {
        SolverResult result = JsonSerializer.Deserialize<SolverResult>(bytes, Options(currentForecast))
            ?? throw new InvalidDataException("录像包中的预计算路线为空。");
        if (!result.TryValidateTurnOutcomes(out string? failure))
            throw new InvalidDataException($"录像路线回合统计不完整：{failure}。");
        return result;
    }

    // 写入或清理失败只损失这条缓存，已经算出的路线照常交付。
    public void StoreFirst(SolverResult result)
        => AncillaryWork.Run("STORE_FAILED", () =>
        {
            if (!result.WasRestoredFromCache
                && result.ResultScope != SolverResultScope.CurrentTurnAdoption
                && !File.Exists(Path))
                StoreCore(SerializeRoute(result), overwrite: false);
        }, Log);

    // Prepare on the search worker. The live controller commits only after accepting that generation.
    internal Action? PrepareVerifiedWrite(SolverResult result)
    {
        if (result.WasRestoredFromCache || result.IsPreliminary
            || result.ResultScope != SolverResultScope.SearchCompletion)
            return null;
        byte[]? bytes = AncillaryWork.Try("SERIALIZE_FAILED", () => SerializeRoute(result), Log);
        return bytes is null ? null : () => AncillaryWork.Run("STORE_FAILED", () => StoreCore(bytes, overwrite: true), Log);
    }

    private void StoreCore(byte[] bytes, bool overwrite)
    {
        string directory = System.IO.Path.GetDirectoryName(Path)!;
        Directory.CreateDirectory(directory);
        string temporary = Path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, Path, overwrite);
        }
        finally
        {
            AncillaryWork.Run("TEMP_CLEANUP_FAILED", () => File.Delete(temporary), Log);
        }
        DirectoryInfo info = new(directory);
        foreach (FileInfo obsolete in info.GetFiles("*.json")
                     .OrderByDescending(file => file.LastWriteTimeUtc).Skip(MaximumEntries)
                     .Concat(info.GetFiles("*" + QuarantineSuffix)
                         .OrderByDescending(file => file.LastWriteTimeUtc).Skip(MaximumQuarantinedEntries)))
            AncillaryWork.Run("CLEANUP_FAILED", obsolete.Delete, Log);
    }

    private const string QuarantineSuffix = ".bad";
    private const int MaximumQuarantinedEntries = 8;

    private static void Log(string message)
        => Entry.Logger.Warn($"[CombatSolver/RouteCache] {message}");

    private static JsonSerializerOptions Options(IntentForecast forecast)
    {
        DefaultJsonTypeInfoResolver resolver = new();
        resolver.Modifiers.Add(info =>
        {
            if (info.Type != typeof(SolverResult))
                return;
            foreach (JsonPropertyInfo property in info.Properties)
            {
                PropertyInfo member = typeof(SolverResult).GetProperty(property.Name)!;
                if (member.GetSetMethod(nonPublic: true) is { } setter)
                    property.Set = (instance, value) => setter.Invoke(instance, [value]);
            }
        });
        JsonSerializerOptions options = new() { TypeInfoResolver = resolver };
        options.Converters.Add(new ForecastReferenceConverter(forecast));
        return options;
    }

    // Forecast contains live Creature/MoveState references. The exact root supplies a
    // newly captured forecast on reload; those objects never enter the cache file.
    private sealed class ForecastReferenceConverter(IntentForecast forecast) : JsonConverter<IntentForecast>
    {
        public override IntentForecast Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.True)
                throw new JsonException("Expected captured-root forecast reference.");
            return forecast;
        }

        public override void Write(Utf8JsonWriter writer, IntentForecast value, JsonSerializerOptions options)
            => writer.WriteBooleanValue(true);
    }
}
