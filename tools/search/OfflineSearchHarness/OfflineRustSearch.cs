using System.Diagnostics;
using System.Security.Cryptography;
using HarmonyLib;
using CombatSolver;
using CombatSolver.HotSearch;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Rooms;

namespace OfflineSearchHarness;

internal static class OfflineRustSearch
{
    private static bool _frozenVersionVerified;

    private static bool ReadFrozenVersion(ref string? __result)
    {
        __result = RustKernelAbi.SupportedGameVersion;
        return false;
    }

    internal static SolverResult Run(
        string id, CombatState combat, CombatRootSnapshot root, SolverDisplayNames names,
        BattleDamageSnapshot damage, SolverSettingsSnapshot settings, SearchPolicySnapshot policy)
    {
        if (!_frozenVersionVerified)
        {
            string simAssembly = typeof(CombatState).Assembly.Location;
            string digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(simAssembly)));
            if (digest != "DDCEB87905B6096DEB7BE975922E24A53992453675DF26DF545B1C46B1826C5D")
                throw new InvalidDataException($"Frozen native checksum mismatch: {digest}");
            // The frozen DLL is versioned by its verified content without calling Godot.OS in this CLR host.
            new Harmony("OfflineSearchHarness.FrozenNativeVersion").Patch(
                AccessTools.Method(typeof(InCombatRustKernelBridge), "TryReadLiveGameVersion"),
                prefix: new HarmonyMethod(AccessTools.Method(typeof(OfflineRustSearch), nameof(ReadFrozenVersion))));
            Console.WriteLine($"[Rust native] {RustKernelAbi.SupportedGameVersion} verified by SHA256 {digest}");
            _frozenVersionVerified = true;
        }

        var clock = Stopwatch.StartNew();
        var potions = InCombatRustKernelPolicyMapper.CaptureEffectivePotions(LocalContext.GetMe(combat)!);
        if (!InCombatRustKernelPolicyMapper.TryBuildPolicy(
                SolverSettings.Current, settings, policy, potions, damage.PotionsUsedSoFar,
                out RustKernelPolicyDto? mapped, out int budget, out string? refusal) || mapped is null)
            throw new InvalidDataException($"Rust policy: {refusal}");
        (RustKernelLiveStateDto live, int priorHpLost) = InCombatLiveStateCapturer.Capture(combat, damage);
        InCombatRustHostMetadata meta = InCombatLiveStateCapturer.CaptureHostMetadata(combat);
        var request = new RustKernelRequestDto(
            AbiVersion: RustKernelAbi.Version,
            RequestId: id,
            LiveState: live,
            CharacterId: meta.CharacterId,
            Ascension: meta.Ascension,
            GameMode: meta.GameMode,
            DominionId: meta.DominionId,
            RunModelIds: meta.RunModelIds,
            EncounterIsWeak: meta.EncounterIsWeak,
            InitialEncounterMonsterCount: meta.InitialEncounterMonsterCount,
            TotalFloor: meta.TotalFloor,
            ActIndex: meta.ActIndex,
            MapCol: meta.MapCol,
            MapRow: meta.MapRow,
            PriorBattleHpLost: priorHpLost,
            SearchBudgetMilliseconds: budget,
            OverallTimeoutMilliseconds: Math.Clamp(budget + 5_000, 5_000, 620_000),
            MaxDegreeOfParallelism: policy.MaxDegreeOfParallelism,
            Policy: mapped,
            PotionRewardReplacementHpCredit: HotPotionPolicy.ReplacementCreditHp(root,
                root.HotRoot.RootState.PotionSlotCount, root.HotRoot.Rules.HasRelic(CombatSolver.HotKernel.HotRelicId.Sozu),
                root.HotRoot.Rules.HasRelic(CombatSolver.HotKernel.HotRelicId.WhiteBeastStatue)),
            IsNonFinalAct3Boss: root.EncounterRoomType == RoomType.Boss
                && meta.ActIndex >= 2 && root.BossHpRelief == BossHpRelief.None,
            InitialBrightestFlameMaxHpSpent: root.InitialBrightestFlameMaxHpSpent,
            HasMurderousModifier: meta.HasMurderousModifier,
            HasUnknownGeneration: root.HotRoot.Rules.HasUnknownGeneration);
        string? evidence = Environment.GetEnvironmentVariable("AB_EVIDENCE");
        if (evidence is not null)
            File.WriteAllText(Path.Combine(evidence, id + ".rust-request.json"),
                System.Text.Json.JsonSerializer.Serialize(request, RustKernelAbi.JsonOptions));
        Console.Error.WriteLine($"[RS FIGHT] {id}");
        RustKernelResponseDto response = InCombatRustKernelBridge.RunInCombatAsync(
            request, null, CancellationToken.None).GetAwaiter().GetResult();
        if (evidence is not null)
            File.WriteAllText(Path.Combine(evidence, id + ".rust-response.json"),
                System.Text.Json.JsonSerializer.Serialize(response, RustKernelAbi.JsonOptions));
        if (response.Outcome != "Succeeded" || response.Result is not { } rust)
            throw new InvalidDataException($"Rust {response.Outcome} {response.FailureCode}: {response.Error}");
        Console.WriteLine($"[Rust search] {id} {rust.Terminal.SearchBoundary} dop={response.EffectiveDegreeOfParallelism}");
        if (!InCombatRustKernelResultMaterializer.TryMaterialize(
            root, names, damage, policy, rust, response.EffectiveDegreeOfParallelism, clock.Elapsed,
            out SolverResult? result, out string? code, out string? detail) || result is null)
            throw new InvalidDataException($"Rust {code}: {detail}");
        return result;
    }
}
