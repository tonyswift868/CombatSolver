using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using CombatSolver;
using CombatSolver.HotKernel;
using CombatSolver.HotSearch;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace OfflineSearchHarness;

internal sealed class RustLockstepOracle : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint AbiVersion();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int StepOracle(nint request, nuint requestLength, out nint response, out nuint responseLength);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void FreeBuffer(nint buffer, nuint length);

    private sealed record OracleResponse(
        int AbiVersion, string Outcome, bool? Won, RustKernelLiveStateDto? State,
        OracleChoice? PendingChoice, string? ErrorCode, string? Error,
        int? EnemyProgressHp, int? EnemyProgressBlock, OracleAccounting? Accounting,
        short[]? RootPotionCosts, ReplayPotionLedger? PotionLedger);

    private sealed record OracleAccounting(int HpLost, int DeathSaveCount, int DeathSaveHp, JsonElement Deaths);
    private sealed record OracleChoice(int MinCount, int MaxCount, IReadOnlyList<int> Candidates);
    private sealed record OracleAction(string Kind, int? CardHandle, int? TargetHandle, int? PotionSlot)
    {
        public IReadOnlyList<IReadOnlyList<int>> Choices { get; init; } = [];
    }

    private readonly nint _library;
    private readonly StepOracle _stepOracle;
    private readonly FreeBuffer _freeBuffer;
    private readonly List<OracleAction> _actions = [];
    private JsonObject _root = null!;
    private RustKernelLiveStateDto _state = null!;
    private Creature[] _combatants = [];
    private OracleAction _action = null!;
    private NativeAccounting? _accounting;
    private HotRootBundle? _potionRoot;
    private int? _expectedPotionCost;
    private ReplayPotionLedger? _expectedLedger;
    private bool _checkAutomaticPotionSpend;
    private CombatRootSnapshot? _ledgerRoot;
    private SolverDisplayNames _ledgerNames = null!;
    private SearchPolicySnapshot _ledgerSearchPolicy = null!;
    private BattleDamageSnapshot _ledgerDamage;
    private HotSearchPolicy _ledgerPolicy;
    private short[] _rootCosts = [];
    private readonly List<HotAction> _fixedLedgerActions = [];
    private short _spendHp;
    private byte _paidUses;
    private bool _checkedBattleAccounting;
    private bool _checkedPotionCost;
    private bool _checkedAutomaticPotionSpend;
    private bool _checkedTerminalPotionLedger;

    public RustLockstepOracle(string libraryPath)
    {
        _library = NativeLibrary.Load(Path.GetFullPath(libraryPath));
        try
        {
            uint version = Marshal.GetDelegateForFunctionPointer<AbiVersion>(
                NativeLibrary.GetExport(_library, "sts2_rs_abi_version"))();
            Equal("ABI", "version", (uint)RustKernelAbi.Version, version);
            _stepOracle = Marshal.GetDelegateForFunctionPointer<StepOracle>(
                NativeLibrary.GetExport(_library, "sts2_rs_step_oracle"));
            _freeBuffer = Marshal.GetDelegateForFunctionPointer<FreeBuffer>(
                NativeLibrary.GetExport(_library, "sts2_rs_free_buffer"));
        }
        catch
        {
            NativeLibrary.Free(_library);
            throw;
        }
    }

    public void Dispose()
    {
        _accounting?.Dispose();
        NativeLibrary.Free(_library);
    }

    public void Start(CombatState combat, bool trackAccounting)
    {
        RustKernelLiveStateDto live = Capture(combat);
        InCombatRustHostMetadata meta = InCombatLiveStateCapturer.CaptureHostMetadata(combat);
        _root = JsonSerializer.SerializeToNode(live, RustKernelAbi.JsonOptions)!.AsObject();
        _root["characterId"] = meta.CharacterId;
        _root["ascension"] = (int)meta.Ascension;
        _root["gameMode"] = meta.GameMode;
        _root["dominionId"] = meta.DominionId;
        _root["hasMurderousModifier"] = meta.HasMurderousModifier;
        _root["runModelIds"] = JsonSerializer.SerializeToNode(meta.RunModelIds);
        _root["encounterIsWeak"] = meta.EncounterIsWeak;
        _root["initialEncounterMonsterCount"] = meta.InitialEncounterMonsterCount;
        _root["totalFloor"] = meta.TotalFloor;
        _root["actIndex"] = meta.ActIndex;
        _root["mapCol"] = meta.MapCol;
        _root["mapRow"] = meta.MapRow;
        if (trackAccounting)
            _accounting = new NativeAccounting(combat, live.Player.CumulativeHpLost);
        _state = RequireState(Invoke(_actions), "root");
        CompareLive("root", live, _state);
    }

    public void Bind(CombatState combat, HotAction action, RealCombatAction native)
    {
        _combatants = combat.Allies.Concat(combat.Enemies).ToArray();
        int? target = native.Target is null ? null
            : _state.Creatures.Single(c => c.CombatId == native.Target.CombatId).Handle;
        if (target is null && native.Potion?.TargetType is TargetType.Self or TargetType.AnyPlayer)
            target = _state.Creatures.Single(c => c.IsPlayer).Handle;
        _action = action.Kind switch
        {
            HotActionKind.PlayCard => new("PlayCard", _state.Player.HandHandles[action.SlotOrHandIdx], target, null),
            HotActionKind.UsePotion => new("UsePotion", null, target, action.SlotOrHandIdx),
            HotActionKind.EndTurn => new("EndTurn", null, null, null),
            HotActionKind.TurnSetup => new("SetupPlayerTurn", null, null, null),
            _ => throw new InvalidOperationException($"No Rust oracle action for {action.Kind}."),
        };
    }

    public void SetRootPotionAudit(CombatState combat, HotRootBundle root, FuzzScenarioSpec spec)
    {
        _potionRoot = root;
        _expectedPotionCost = spec.ExpectedPotionCostHp;
        _expectedLedger = spec.ExpectedPotionLedger;
        _checkAutomaticPotionSpend = spec.CheckAutomaticPotionSpend;
        if (_expectedLedger is null && !_checkAutomaticPotionSpend)
            return;

        _ledgerRoot = CombatRootSnapshot.Capture(combat);
        _ledgerNames = SolverDisplayNames.Capture(combat);
        _ledgerDamage = new(0, 0, 0, []);
        _ledgerSearchPolicy = new(SolverSearchProfile.Default, SolverPotionPolicy.Smart,
            new(SolverPotionPolicy.Smart, []), false, false, true, false, 1, null, false, null,
            BossHpStrategy.MinimizeHpLoss, BossHpStrategy.MinimizeHpLoss, 0, new(_ => { }, _ => { }));
        CombatHotState state = root.RootState;
        _rootCosts = HotPotionPolicy.BuildRootSlotCosts(_ledgerRoot, in state, root.Rules, _ledgerSearchPolicy.PotionStrategy.Thresholds);
        _ledgerPolicy = new HotSearchPolicy(_ledgerRoot, _ledgerDamage, _ledgerSearchPolicy,
            root.Rules, in state, _rootCosts);
    }

    public void RecordManagedAction(HotAction action, in CombatHotState before, in CombatHotState after)
    {
        if (_expectedLedger is null && !_checkAutomaticPotionSpend)
            return;

        _fixedLedgerActions.Add(action);
        if (action.Kind != HotActionKind.UsePotion)
            return;

        int slot = action.SlotOrHandIdx;
        if (!HotPotionPolicy.TryClassifyPotionUseForPass(in before, slot, before.Potions[slot],
                _potionRoot!.Rules, _rootCosts, in _ledgerPolicy, true, true, true, 0, -1,
                out _, out _, out _, out byte paidUses, out _))
            throw new InvalidDataException($"Cannot audit fixed potion use in slot {slot}.");
        _spendHp += (short)HotPotionPolicy.ComputePotionSpendHp(in before, in after, slot,
            _potionRoot.Rules, _rootCosts, in _ledgerPolicy);
        _paidUses += paidUses;
    }

    public RustKernelLiveStateDto LastState => _state;

    public void CompareAfter(
        CombatState combat, HotCombatOutcome liveOutcome, in CombatHotState hot,
        IReadOnlyList<LockstepChoicePrompt> nativePrompts, int step, bool compareManaged = true)
    {
        string label = $"step {step} {_action.Kind}";
        List<IReadOnlyList<int>> choices = [];
        foreach (LockstepChoicePrompt native in nativePrompts)
        {
            OracleResponse pending = Invoke(_actions.Append(_action with { Choices = choices }));
            if (pending.Outcome != "NeedsChoice" || pending.PendingChoice is not { } rust)
                throw Mismatch(label, "choice", "NeedsChoice", pending.Outcome);
            RustKernelLiveStateDto rustState = RequireState(pending, label);
            Equal(label, "choice min", native.Min, rust.MinCount);
            Equal(label, "choice max", native.Max, rust.MaxCount);
            string[] nativeCards = native.Options.Select(CardKey).ToArray();
            string[] rustCards = CardKeys(rustState, rust.Candidates);
            Equal(label, "choice candidates", nativeCards, rustCards);
            choices.Add(native.Selection);
        }

        _actions.Add(_action with { Choices = choices });
        OracleResponse response = Invoke(_actions);
        _state = RequireState(response, label);
        string expected = liveOutcome == HotCombatOutcome.Ongoing ? "Ok" : "CombatEnded";
        Equal(label, "rust outcome", expected, response.Outcome);
        if (liveOutcome != HotCombatOutcome.Ongoing)
            Equal(label, "rust won", liveOutcome == HotCombatOutcome.Victory, response.Won);

        RustKernelPlayerCountersDto counters = _state.Player.Counters;
        if (_accounting is { } accounting)
        {
            accounting.Compare(label, response.Accounting, counters, in hot);
            _checkedBattleAccounting = true;
        }
        Equal(label, "Show Off rewards", (int?)hot.ShowOffRewards, counters.ShowOffRewards);
        Equal(label, "Show Off growth events", (int?)hot.Growth[10], counters.ShowOffGrowthEvents);

        // The game drains its end-of-combat cleanup after the action. Hold the battle
        // creatures by reference so terminal damage and removals remain observable.
        foreach (Creature creature in _combatants)
        {
            var rust = _state.Creatures.SingleOrDefault(c => c.CombatId == creature.CombatId);
            if (rust is null)
                throw Mismatch(label, $"creature {creature.CombatId}", creature.ModelId.Entry, "<missing>");
            Equal(label, $"rust creature {creature.CombatId} HP", creature.CurrentHp, rust.CurrentHp);
            Equal(label, $"rust creature {creature.CombatId} dead", creature.IsDead, rust.CurrentHp <= 0);
        }
        if (liveOutcome == HotCombatOutcome.Ongoing)
        {
            RustKernelLiveStateDto live = Capture(combat);
            CompareLive(label, live, _state);
            CompareSteamProgress(label, live, response, in hot);
        }
        else
        {
            var player = LocalContext.GetMe(combat) ?? throw new InvalidDataException("No terminal player.");
            CompareRng(label, "run", combat.RunState.Rng.ToSerializable().Rngs.ToDictionary(
                kv => kv.Key.ToString(), kv => RngWords(kv.Value)), _state.RunRngs);
            CompareRng(label, "player", player.PlayerRng.ToSerializable().Rngs.ToDictionary(
                kv => kv.Key.ToString(), kv => RngWords(kv.Value)), _state.PlayerRngs);
        }
        Console.WriteLine($"[ORACLE] {label} Rust matches native; outcome={liveOutcome}; prompts={choices.Count}");
        if (!compareManaged)
            return;
        Equal(label, "C# outcome", liveOutcome, hot.TerminalOutcome);
        if (liveOutcome == HotCombatOutcome.Ongoing)
        {
            var livePlayer = LocalContext.GetMe(combat)?.PlayerCombatState
                ?? throw new InvalidDataException("No ongoing player.");
            Equal(label, "C# energy", livePlayer.Energy, hot.Energy);
            Equal(label, "C# hand count", livePlayer.Hand.Cards.Count, hot.HandCount);
        }
        foreach (Creature creature in _combatants)
        {
            if (creature.IsPlayer)
            {
                Equal(label, "C# player HP", creature.CurrentHp, hot.Player.CurrentHp);
                continue;
            }
            for (int i = 0; i < hot.EnemyCount; i++)
            {
                if (hot.Enemies[i].Vital.CombatId != creature.CombatId)
                    continue;
                Equal(label, $"C# creature {creature.CombatId} HP", creature.CurrentHp, hot.Enemies[i].Vital.CurrentHp);
                break;
            }
        }
        if (_action.PotionSlot is { } slot && _potionRoot is { } potionRoot)
        {
            CombatHotState root = potionRoot.RootState;
            HotPotionDef potion = potionRoot.Rules.Potions[root.Potions[slot]];
            int managed = HotPotionPolicy.ComputePotionDefCost(potion, false, root.Player.MaxHp, PotionHpThresholds.Default);
            int? rustCost = response.RootPotionCosts?[slot];
            HotFastSummary summary = HotEvaluator.ExtractStage1(in hot, default);
            Console.WriteLine($"[ORACLE] {label} potion belt={JsonSerializer.Serialize(_state.Player.PotionSlots)}; " +
                $"rootCSharpCost={managed}; rootRustCost={rustCost}; generatedMask={hot.CombatGeneratedPotionMask}; " +
                $"empty={summary.EmptyPotionSlots}; alchemize={summary.AlchemizeCount}; playerHP={hot.Player.CurrentHp}");
            if (_expectedPotionCost is { } expectedCost)
            {
                if (managed != expectedCost || rustCost != expectedCost)
                    throw new InvalidDataException($"[ORACLE DIFF] {label} root potion cost HP: v1.0.7 policy={expectedCost}; C#={managed}; Rust={rustCost}");
                _checkedPotionCost = true;
            }
        }
        if (_checkAutomaticPotionSpend)
        {
            if (!_root["player"]!["potionSlots"]!.AsArray().Any(potion => potion?.GetValue<string>() == "POTION.FAIRY_IN_A_BOTTLE"))
                throw new InvalidDataException("Automatic spend fixture does not start with Fairy.");
            Equal(label, "native-verified Rust potion slots after automatic use", true,
                _state.Player.PotionSlots.All(static potion => potion is null));

            SolverResult materialized = HotPlanMaterializer.MaterializeFromSteps(
                _ledgerRoot!, _ledgerNames, _ledgerDamage, _ledgerSearchPolicy, _potionRoot!, in _ledgerPolicy,
                _rootCosts, _fixedLedgerActions.ToArray(), [], default, default);
            PredictedPotionUse use = materialized.PotionUses.Single();
            int totalSpend = materialized.PotionStrategicCostByTurn.Values.Sum();
            Console.WriteLine($"[AUTOMATIC-POTION] potion={use.PotionId} automatic={use.Automatic} charge={use.StrategicHpCost} turnSpend={totalSpend}");
            Equal(label, "automatic Fairy", ("FAIRY_IN_A_BOTTLE", true), (use.PotionId, use.Automatic));
            Equal(label, "automatic spend HP", 0, use.StrategicHpCost);
            Equal(label, "automatic-only turn spend HP", 0, totalSpend);
            _checkedAutomaticPotionSpend = true;
        }

        if (_expectedLedger is { } expectedLedger && liveOutcome == HotCombatOutcome.Victory)
        {
            CheckTerminalPotionLedger(label, in hot, response.PotionLedger, expectedLedger);
            _checkedTerminalPotionLedger = true;
        }
        Console.WriteLine($"[ORACLE] {label} C# matches native; playerHP={hot.Player.CurrentHp}; energy={hot.Energy}; hand={hot.HandCount}");
    }

    public void AssertFixedReplayAuditsExecuted(FuzzScenarioSpec spec)
    {
        if (spec.BattleAccounting && !_checkedBattleAccounting)
            throw new InvalidDataException("The declared BattleAccounting assertion did not run.");
        if (spec.ExpectedPotionLedger is not null && !_checkedTerminalPotionLedger)
            throw new InvalidDataException("The declared terminal potion ledger assertion did not run at a native victory.");
        if (spec.ExpectedPotionCostHp is not null && !_checkedPotionCost)
            throw new InvalidDataException("The declared root potion cost assertion did not run.");
        if (spec.CheckAutomaticPotionSpend && !_checkedAutomaticPotionSpend)
            throw new InvalidDataException("The declared automatic potion spend assertion did not run.");
    }

    private void CheckTerminalPotionLedger(string label, in CombatHotState state,
        ReplayPotionLedger? rust, ReplayPotionLedger expected)
    {
        HotFastSummary summary = HotEvaluator.ExtractStage1(in state, in _ledgerPolicy);
        HotSearchNode node = new()
        {
            ActionCount = (ushort)_fixedLedgerActions.Count,
            Outcome = HotCombatOutcome.Victory,
            PlayerHp = summary.PlayerHp,
            Turn = (byte)summary.Turn,
            PotionStrategicCost = _spendHp,
            PotionCount = _paidUses,
            OptionalPaidPotionCount = _paidUses,
            ExplicitPotionCount = _paidUses,
            AlchemizeCount = summary.AlchemizeCount,
            EmptyPotionSlots = summary.EmptyPotionSlots,
            Cold = HotColdSidecar.WithPotionInventory(null, summary.PotionInventoryCreditHp),
        };
        nint outcomeOffset = System.Runtime.CompilerServices.Unsafe.ByteOffset(
            ref System.Runtime.CompilerServices.Unsafe.As<HotSearchNode, byte>(ref node),
            ref System.Runtime.CompilerServices.Unsafe.As<HotCombatOutcome, byte>(ref node.Outcome));
        Console.WriteLine($"[ORACLE] node size={System.Runtime.CompilerServices.Unsafe.SizeOf<HotSearchNode>()}; outcomeOffset={outcomeOffset}");
        HotRouteKey candidate = HotRouteQuality.Capture(in node, in _ledgerPolicy);
        SolverResult result = HotPlanMaterializer.MaterializeFromSteps(_ledgerRoot!, _ledgerNames,
            _ledgerDamage, _ledgerSearchPolicy, _potionRoot!, in _ledgerPolicy, _rootCosts,
            _fixedLedgerActions.ToArray(), [], in candidate, default);
        HotRouteKey materialized = HotRouteQuality.FromSolverResult(result, in _ledgerPolicy);
        Console.WriteLine($"[ORACLE] {label} terminal potion ledger expected={expected}; C# candidate={AsLedger(candidate)}; C# materialized={AsLedger(materialized)}; Rust={rust}");
        Equal(label, "fixed-route potion ledger (C# candidate, C# materialized, Rust)",
            new[] { expected, expected, expected }, new[] { AsLedger(candidate), AsLedger(materialized), rust });

        Equal(label, "replayed inventory HP", expected.InventoryHp, result.Snapshot.PotionInventoryCreditHp);
        Equal(label, "replayed potion spend HP", expected.SpendHp, result.PotionStrategicCostByTurn.Values.Sum());

        SearchPolicySnapshot requirePotion = _ledgerSearchPolicy with
        {
            PotionPolicy = SolverPotionPolicy.RequireAtLeastOne,
            PotionStrategy = new(SolverPotionPolicy.RequireAtLeastOne, []),
        };
        SolverResult searched = HotSearchCoordinator.Solve(_ledgerRoot!, _ledgerNames, _ledgerDamage,
            requirePotion, CancellationToken.None, null);
        HotRouteKey searchedKey = HotRouteQuality.FromSolverResult(searched, in _ledgerPolicy);
        Equal(label, "searched route won", true, searchedKey.Won);
        Equal(label, "searched route potion ledger", expected, AsLedger(searchedKey));
        Console.WriteLine($"[ORACLE] {label} searched route ledger={AsLedger(searchedKey)}; nodes={searched.TotalExpandedNodes}");

        // Both fixed Brew cases win at opening HP and have no other persistent credit.
        static ReplayPotionLedger AsLedger(HotRouteKey key) =>
            new(key.RawPotionStrategicCost, key.NetPersistentHpDeltaCenti / 100,
                key.NetPotionOpportunityCostCenti - key.NetPersistentHpDeltaCenti);
    }

    private static RustKernelRngStreamDto RngWords(SerializableRng rng) =>
        new(rng.counter, rng.state0, rng.state1, rng.state2, rng.state3);

    private static void CompareSteamProgress(
        string label, RustKernelLiveStateDto live, OracleResponse rust, in CombatHotState hot)
    {
        if (live.EnemyHandles.Count != 1)
            return;
        RustKernelCreatureDto enemy = live.Creatures.Single(c => c.Handle == live.EnemyHandles[0]);
        if (enemy.MonsterId != "MONSTER.WATERFALL_GIANT")
            return;
        string? move = enemy.Monster?.NextMoveId;
        int phase = move switch { "ABOUT_TO_BLOW_MOVE" => 1, "EXPLODE_MOVE" => 2, _ => 0 };
        if (phase == 0)
            return;
        Equal(label, "C# Steam phase", phase, (int)hot.Enemies[0].SteamPhase);
        Equal(label, "Rust Steam intent", move, rust.State!.Creatures.Single(c => c.CombatId == enemy.CombatId).Monster?.NextMoveId);
        HotFastSummary summary = HotEvaluator.ExtractStage1(in hot, default);
        Equal(label, "Steam progress HP (C#, Rust)", "0/0", $"{summary.EnemyHpSum}/{rust.EnemyProgressHp}");
        Equal(label, "Steam progress block (C#, Rust)", "0/0", $"{summary.EnemyBlockSum}/{rust.EnemyProgressBlock}");
    }

    private static RustKernelLiveStateDto Capture(CombatState combat) =>
        InCombatLiveStateCapturer.Capture(combat, new BattleDamageSnapshot(0, 0, 0, [])).LiveState;

    private static void CompareLive(string label, RustKernelLiveStateDto native, RustKernelLiveStateDto rust)
    {
        Equal(label, "round", native.RoundNumber, rust.RoundNumber);
        Equal(label, "current side", native.CurrentSide, rust.CurrentSide);
        Equal(label, "player turn", native.Player.TurnNumber, rust.Player.TurnNumber);
        Equal(label, "player phase", native.Player.Phase, rust.Player.Phase);
        Equal(label, "player HP", native.Player.CurrentHp, rust.Player.CurrentHp);
        Equal(label, "player block", native.Player.Block, rust.Player.Block);
        Equal(label, "player energy", native.Player.Energy, rust.Player.Energy);
        Equal(label, "player stars", native.Player.Stars, rust.Player.Stars);
        Equal(label, "player potions", native.Player.PotionSlots, rust.Player.PotionSlots);
        Equal(label, "hand", CardKeys(native, native.Player.HandHandles), CardKeys(rust, rust.Player.HandHandles));
        Equal(label, "draw", CardKeys(native, native.Player.DrawHandles), CardKeys(rust, rust.Player.DrawHandles));
        Equal(label, "discard", CardKeys(native, native.Player.DiscardHandles), CardKeys(rust, rust.Player.DiscardHandles));
        Equal(label, "exhaust", CardKeys(native, native.Player.ExhaustHandles), CardKeys(rust, rust.Player.ExhaustHandles));
        Equal(label, "play", CardKeys(native, native.Player.PlayHandles), CardKeys(rust, rust.Player.PlayHandles));
        var nativeCosts = CombatStarCosts(native);
        var rustCosts = CombatStarCosts(rust);
        Equal(label, "ordered temporary star costs", nativeCosts, rustCosts);
        CompareRng(label, "run", native.RunRngs, rust.RunRngs);
        CompareRng(label, "player", native.PlayerRngs, rust.PlayerRngs);
        foreach (RustKernelCreatureDto creature in native.Creatures.Where(c => c.Monster is not null))
        {
            RustKernelCreatureDto? rustCreature = rust.Creatures.SingleOrDefault(c => c.CombatId == creature.CombatId);
            Equal(label, $"{creature.CombatId} monster block", creature.Block, rustCreature?.Block);
            Equal(label, $"{creature.CombatId} monster RNG", creature.Monster!.Rng, rustCreature?.Monster?.Rng);
        }
        Equal(label, "damage deaths", DamageDeaths(native), DamageDeaths(rust));
    }

    private static IReadOnlyList<RustKernelTemporaryStarCostDto>[] CombatStarCosts(RustKernelLiveStateDto state)
    {
        var cards = state.Cards.ToDictionary(card => card.Handle);
        return state.Player.HandHandles.Concat(state.Player.DrawHandles).Concat(state.Player.DiscardHandles)
            .Concat(state.Player.ExhaustHandles).Concat(state.Player.PlayHandles)
            .Select(handle => cards[handle].TemporaryStarCosts).ToArray();
    }

    private static void CompareRng(
        string label, string owner, IReadOnlyDictionary<string, RustKernelRngStreamDto> native,
        IReadOnlyDictionary<string, RustKernelRngStreamDto> rust)
    {
        Equal(label, $"{owner} RNG names", native.Keys.Order().ToArray(), rust.Keys.Order().ToArray());
        foreach ((string stream, RustKernelRngStreamDto state) in native.OrderBy(x => x.Key))
            Equal(label, $"{owner} RNG {stream}", state, rust[stream]);
    }

    private static uint?[] DamageDeaths(RustKernelLiveStateDto state) =>
        state.DamageHistory.Where(e => e.WasTargetKilled)
            .Select(e => state.Creatures.Single(c => c.Handle == e.ReceiverCreatureHandle).CombatId).ToArray();

    private static string CardKey(CardModel card) => $"{card.Id.Entry}+{card.CurrentUpgradeLevel}";

    private static string[] CardKeys(RustKernelLiveStateDto state, IReadOnlyList<int> pile) =>
        pile.Select(handle => state.Cards.Single(c => c.Handle == handle))
            .Select(c => $"{c.CardId.Split('.').Last()}+{c.UpgradeLevel}").ToArray();

    private static RustKernelLiveStateDto RequireState(OracleResponse response, string label) =>
        response.State ?? throw Mismatch(label, "rust oracle", "state", $"{response.ErrorCode}: {response.Error}");

    private unsafe OracleResponse Invoke(IEnumerable<OracleAction> actions)
    {
        byte[] request = JsonSerializer.SerializeToUtf8Bytes(
            new { state = _root, actions, traceDeaths = _accounting is not null, auditPotionLedger = _expectedLedger is not null }, RustKernelAbi.JsonOptions);
        fixed (byte* requestPtr = request)
        {
            int code = _stepOracle((nint)requestPtr, (nuint)request.Length, out nint buffer, out nuint length);
            try
            {
                if (code != 0 || buffer == 0)
                    throw new InvalidOperationException($"Rust oracle ABI returned {code}.");
                var bytes = new ReadOnlySpan<byte>((void*)buffer, checked((int)length));
                OracleResponse response = JsonSerializer.Deserialize<OracleResponse>(bytes, RustKernelAbi.JsonOptions)
                    ?? throw new InvalidDataException("Rust oracle returned an empty response.");
                Equal("ABI", "version", RustKernelAbi.Version, response.AbiVersion);
                return response;
            }
            finally
            {
                if (buffer != 0)
                    _freeBuffer(buffer, length);
            }
        }
    }

    private static void Equal<T>(string step, string field, T native, T actual)
    {
        // Canonical JSON also compares ordered piles and the full 64-bit RNG words.
        string expectedJson = JsonSerializer.Serialize(native);
        string actualJson = JsonSerializer.Serialize(actual);
        if (expectedJson != actualJson)
            throw Mismatch(step, field, expectedJson, actualJson);
    }

    private static InvalidDataException Mismatch(string step, string field, string native, string actual) =>
        new($"[ORACLE DIFF] {step} {field}: native={native}; actual={actual}");

    private sealed class NativeAccounting : IDisposable
    {
        private const string PatchId = "OfflineSearchHarness.Lockstep.NativeAccounting";
        private static NativeAccounting? _active;
        private readonly Harmony _harmony = new(PatchId);
        private readonly CombatState _combat;
        private readonly Creature _player;
        private readonly List<object?[]> _deaths = [];
        private int _hpLost;
        private int _deathSaveCount;
        private int _deathSaveHp;
        private int _relicDeathSaveHp;
        private int _potionDeathSaveHp;
        private AbstractModel? _deathPreventer;

        public NativeAccounting(CombatState combat, int hpLost)
        {
            _combat = combat;
            _player = LocalContext.GetMe(combat)?.Creature ?? throw new InvalidDataException("No accounting player.");
            _hpLost = hpLost;
            var afterDeath = AccessTools.Method(typeof(Hook), nameof(Hook.AfterDeath),
                [typeof(IRunState), typeof(ICombatState), typeof(Creature), typeof(CardModel), typeof(bool), typeof(float)]);
            _harmony.Patch(afterDeath, prefix: new HarmonyMethod(typeof(NativeAccounting), nameof(ObserveDeath)));
            var afterPreventingDeath = AccessTools.Method(typeof(Hook), nameof(Hook.AfterPreventingDeath),
                [typeof(IRunState), typeof(ICombatState), typeof(AbstractModel), typeof(Creature)]);
            _harmony.Patch(afterPreventingDeath,
                prefix: new HarmonyMethod(typeof(NativeAccounting), nameof(ObserveDeathPreventer)));
            _active = this;
            _player.CurrentHpChanged += OnHpChanged;
        }

        private static void ObserveDeath(ICombatState __1, Creature __2, bool __4)
        {
            if (_active is not { } current || !ReferenceEquals(current._combat, __1))
                return;
            current._deaths.Add([__2.CombatId, __4]);
            if (__4 && ReferenceEquals(current._player, __2))
                current._deathSaveCount++;
        }

        private static void ObserveDeathPreventer(ICombatState __1, AbstractModel __2, Creature __3)
        {
            if (_active is { } current && ReferenceEquals(current._combat, __1) && ReferenceEquals(current._player, __3))
                current._deathPreventer = __2;
        }

        private void OnHpChanged(int before, int after)
        {
            _hpLost += Math.Max(0, before - after);
            if (before == 0 && after > 0)
            {
                _deathSaveHp += after;
                if (_deathPreventer is LizardTail)
                    _relicDeathSaveHp += after;
                if (_deathPreventer is FairyInABottle)
                    _potionDeathSaveHp += after;
                _deathPreventer = null;
            }
        }

        public void Compare(string label, OracleAccounting? rust, RustKernelPlayerCountersDto counters, in CombatHotState hot)
        {
            if (rust is null)
                throw new InvalidDataException("Missing Rust battle accounting.");
            Equal(label, "ordered deaths", JsonSerializer.Serialize(_deaths), rust.Deaths.GetRawText());
            int[] expected = [_hpLost, _deathSaveCount, _deathSaveHp];
            int[] managed = [hot.Counters[(int)HotCounterSlot.PlayerCumulativeHpLost], hot.DeathSaveUseCount,
                hot.DeathSavePotionHpRestored + hot.DeathSaveRelicHpRestored];
            int[] nativeRust = [rust.HpLost, rust.DeathSaveCount, rust.DeathSaveHp];
            Console.WriteLine($"[ACCOUNTING] {label} native={string.Join('/', expected)} C#={string.Join('/', managed)} Rust={string.Join('/', nativeRust)} deaths={rust.Deaths.GetRawText()}");
            Equal(label, "HP lost/death saves/HP restored (C#)", expected, managed);
            Equal(label, "HP lost/death saves/HP restored (Rust)", expected, nativeRust);
            int?[] expectedSources = [_relicDeathSaveHp, _potionDeathSaveHp];
            int?[] managedSources = [hot.DeathSaveRelicHpRestored, hot.DeathSavePotionHpRestored];
            int?[] rustSources = [counters.DeathSaveRelicHpRestored, counters.DeathSavePotionHpRestored];
            Console.WriteLine($"[ACCOUNTING] {label} restored by relic/potion native={string.Join('/', expectedSources)} C#={string.Join('/', managedSources)} Rust={string.Join('/', rustSources)}");
            Equal(label, "HP restored by relic/potion (C#)", expectedSources, managedSources);
            Equal(label, "HP restored by relic/potion (Rust)", expectedSources, rustSources);
        }

        public void Dispose()
        {
            _active = null;
            _player.CurrentHpChanged -= OnHpChanged;
            _harmony.UnpatchAll(PatchId);
        }
    }
}
