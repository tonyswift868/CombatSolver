using CombatSolver;
using CombatSolver.HotKernel;
using CombatSolver.HotSearch;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Runs;

namespace OfflineSearchHarness;

internal static class PotionEconomyChecks
{
    private const string Fortifier = "FORTIFIER";
    private const string Alchemize = "ALCHEMIZE";
    private const string Strike = "STRIKE_SILENT";
    private const string Seed = "STRATF2_0";

    public static int Run(string[] args)
    {
        if (args is not [("native" or "managed" or "rust"), _, _])
            throw new ArgumentException("Use --verify-potion-economy <native|managed|rust> <mod-directory> <case>.");
        string backend = args[0];
        if (backend == "rust")
            InCombatRustKernelBridge.ModDirectoryOverrideForTesting = Path.GetFullPath(args[1]);

        var loop = new MainLoopContext();
        string workspace = Path.Combine(Path.GetTempPath(), "potion-economy-checks");
        var options = new HarnessOptions
        {
            Profile = "Medium", BudgetMilliseconds = 4000, MaxDegreeOfParallelism = 1,
            WorkspaceDirectory = workspace, OutputDirectory = workspace,
        };
        GameBootstrap.EnsureBootstrapped(loop, options);
        string id = args[2];
        if (id == "centi" && backend == "managed")
        {
            CheckCenti();
            return 0;
        }
        try
        {
            if (id is "extreme" or "fairy")
                CheckTerminal(loop, options, backend, id);
            else
                CheckBelt(loop, options, backend, id);
            Console.WriteLine($"PASS {backend}/{id}");
            return 0;
        }
        finally
        {
            RealCombatDriver.CleanupActiveRun();
            BattleDamageTracker.Reset();
        }
    }

    private static void CheckTerminal(MainLoopContext loop, HarnessOptions options, string backend, string id)
    {
        const string Fairy = "FAIRY_IN_A_BOTTLE";
        bool extreme = id == "extreme";
        int startHp = extreme ? 22_000_060 : 1;
        CombatState combat = RealCombatDriver.StartCombat(loop, new CombatSetupSpec
        {
            CharacterId = "SILENT", EncounterId = "FUZZY_WURM_CRAWLER_WEAK", Seed = Seed,
            ClearStarterDeck = true, ClearStarterRelics = true, PlayerHp = startHp,
            PlayerMaxHp = extreme ? startHp : 80,
            Cards = [new(Strike)], Potions = extreme ? [] : [Fairy], PotionSlotCount = 1,
            InitialPowers = [new("STRENGTH_POWER", extreme ? 22_000_000 : 2, OnPlayer: false, EnemyIndex: 0)],
        });
        Player player = LocalContext.GetMe(combat)!;
        Creature enemy = combat.Enemies.Single(e => e.IsAlive);
        enemy.SetCurrentHpInternal(12);
        Require(player.Creature.CurrentHp == startHp, "Native root HP was clipped.");
        SolverResult? result = backend == "native" ? null : Solve(options, backend, id, combat, PotionHpThresholds.Default, []);
        int nativeReviveHp = 0;
        player.Creature.CurrentHpChanged += (before, after) =>
        {
            if (before <= 0 && after > 0)
                nativeReviveHp += after - before;
        };

        HotCombatOutcome outcome;
        string route;
        if (result == null)
        {
            RealCombatAction StrikeEnemy() => RealCombatAction.PlayCard(
                player.PlayerCombatState!.Hand.Cards.Single(c => c.Id.Entry == Strike), enemy);
            RunAction(loop, combat, StrikeEnemy());
            RunAction(loop, combat, RealCombatAction.EndTurn());
            outcome = RunAction(loop, combat, StrikeEnemy());
            route = $"{Strike} -> EndTurn -> {Strike}";
        }
        else
        {
            (outcome, route) = Replay(loop, combat, result);
        }

        int endHp = player.Creature.CurrentHp;
        int deathSaves = !extreme && player.PotionSlots[0] == null ? 1 : 0;
        // Native HP and revival events are the oracle. A Fairy heal adds no route value and carries a 9x premium.
        long rawCenti = ((long)endHp - startHp - 10L * nativeReviveHp) * 100;
        int expectedCenti = (int)Math.Clamp(rawCenti, int.MinValue + 1L, int.MaxValue);
        Console.WriteLine($"{backend}/{id} seed={Seed} native={outcome} hp={startHp}->{endHp} " +
            $"route=[{route}] nativeDeathSaves={deathSaves} restored={nativeReviveHp} " +
            $"nativeCenti={rawCenti} expectedCenti={expectedCenti} " +
            $"solverCenti={result?.ComparisonQuality?.NetPersistentHpDeltaCenti} " +
            $"solverRestored={result?.Snapshot.DeathSaveHpRestored} stage={result?.EscalationStage}");
        Require(outcome == HotCombatOutcome.Victory && endHp > 0, "Expected native victory.");
        Require(extreme ? rawCenti < int.MinValue : deathSaves == 1 && nativeReviveHp > 0,
            "Expected a loss beyond centi-HP range or a native Fairy trigger.");
        if (result != null)
        {
            Require(result.Snapshot.AllEnemiesDead && endHp == result.Snapshot.PlayerHp && result.CombatEndedTurn == 2,
                "Solver did not predict the native turn-two victory.");
            Require(result.Snapshot.DeathSaveUseCount == deathSaves && result.Snapshot.DeathSaveHpRestored == nativeReviveHp
                && result.ExplicitPotionCount == 0 && result.Snapshot.PotionInventoryCreditHp == 0
                && result.ComparisonQuality?.NetPotionOpportunityCostCenti == 0,
                "Automatic Fairy is one death save and not a manual purchase or inventory credit.");
            Require(result.ComparisonQuality?.NetPersistentHpDeltaCenti == expectedCenti,
                $"Expected terminal value {expectedCenti} centi-HP.");
        }
    }

    private static void CheckCenti()
    {
        int loss = HotRouteQuality.ComputeNetPersistentHpDeltaCenti(1, 0, 22_000_001, 22_000_001, 22_000_001,
            0, 0, BossHpRelief.None, false);
        int cancelled = HotRouteQuality.ComputeNetPersistentHpDeltaCenti(1, 0, 22_000_001, 22_000_001, 22_000_001,
            0, 22_000_002, BossHpRelief.None, false);
        int deathSave = HotRouteQuality.ComputeNetPersistentHpDeltaCenti(2_500_001, 0, 1, 10_000_000, 10_000_000,
            2_500_000, 0, BossHpRelief.None, false);
        int rounded = HotRouteQuality.RoundCentiToHp(int.MaxValue);
        int roundedNegative = HotRouteQuality.RoundCentiToHp(int.MinValue);
        HotRouteKey a = default(HotRouteKey) with { HasCentiPrecision = true, NetPersistentHpDeltaCenti = int.MinValue + 1 };
        HotRouteKey b = a with { NetPersistentHpDeltaCenti = int.MaxValue };
        int saved = HotPotionPolicy.HpSavedWholeHp(in a, in b);
        HotSearchPolicy policy = default;
        int cost = HotPotionPolicy.ComputeNetPotionOpportunityCostCenti(22_000_000, 1, in policy);
        Console.WriteLine($"managed/centi loss={loss} cancelled={cancelled} deathSave={deathSave} " +
            $"round={rounded}/{roundedNegative} saved={saved} spend={cost}");
        Require(loss == int.MinValue + 1 && cancelled == 200 && deathSave == int.MinValue + 1
            && rounded == 21_474_836 && roundedNegative == -21_474_836 && saved == 42_949_673 && cost == int.MaxValue,
            "Expected wide centi-HP arithmetic with saturation only after combining the ledger.");
    }

    private static void CheckBelt(MainLoopContext loop, HarnessOptions options, string backend, string id)
    {
        if (id is not ("burst" or "keep" or "sozu" or "force" or "free" or "require" or "burst-max" or "burst-max-keep"))
            throw new ArgumentException($"Unknown potion economy case {id}.");
        bool sozu = id is "sozu" or "force";
        bool fullHealth = id is "burst-max" or "burst-max-keep";
        bool drink = id is "burst" or "force" or "free" or "require" or "burst-max";
        int price = id switch { "keep" or "burst-max-keep" => 100, "free" => 0, _ => 1 };
        CombatState combat = RealCombatDriver.StartCombat(loop, new CombatSetupSpec
        {
            CharacterId = "SILENT", EncounterId = "FUZZY_WURM_CRAWLER_WEAK", Seed = Seed,
            ClearStarterDeck = true, ClearStarterRelics = true, PlayerHp = 60, PlayerMaxHp = fullHealth ? 60 : 80,
            Cards = [new(Alchemize), new(Strike)], Potions = [Fortifier], PotionSlotCount = 2,
            Relics = sozu ? ["SOZU"] : [],
            InitialPowers = [new("BURST_POWER", 1)],
        });
        Player player = LocalContext.GetMe(combat)!;
        Creature enemy = combat.Enemies.Single(e => e.IsAlive);
        enemy.SetCurrentHpInternal(6);
        Require(player.Creature.Block == 0 && player.PotionSlots[1] == null, "Expected 0 block and a half-empty belt.");
        var thresholds = PotionHpThresholds.Default.WithOverride(Fortifier, price);
        SolverResult? result = backend == "native" ? null : Solve(options, backend, id, combat, thresholds,
            id == "force" ? [new(0, Fortifier, SolverPotionDirective.Force)] : [],
            id == "require" ? SolverPotionPolicy.RequireAtLeastOne : SolverPotionPolicy.Smart);

        HotCombatOutcome outcome;
        string route;
        if (result == null)
        {
            if (drink)
                RunAction(loop, combat, RealCombatAction.UsePotion(player.PotionSlots[0]!, player.Creature));
            RunAction(loop, combat, RealCombatAction.PlayCard(player.PlayerCombatState!.Hand.Cards.Single(c => c.Id.Entry == Alchemize), null));
            outcome = RunAction(loop, combat, RealCombatAction.PlayCard(player.PlayerCombatState!.Hand.Cards.Single(c => c.Id.Entry == Strike), enemy));
            route = (drink ? Fortifier + " -> " : "") + Alchemize + " -> " + Strike;
        }
        else
        {
            (outcome, route) = Replay(loop, combat, result);
        }

        string?[] belt = player.PotionSlots.Select(p => p?.Id.Entry).ToArray();
        bool drankFortifier = result == null ? drink : result.BestNode.Actions.Any(a =>
            a.Kind == PlanActionKind.UsePotion && a.PotionSlot == 0 && a.PotionId == Fortifier);
        int credit = player.PotionSlots.Skip(drankFortifier ? 0 : 1).Where(p => p != null).Sum(p =>
        {
            var potionId = HotPotionCatalog.FindByEntry(p!.Id.Entry);
            return PotionValuationRegistry.HasZeroCarryValue(potionId, p.Rarity) ? 0
                : thresholds.TryGetOverride(p.Id.Entry, out int value) ? value
                : PotionValuationRegistry.DefaultCarryHp(potionId, player.Creature.MaxHp);
        });
        int spend = drankFortifier && id != "force" ? price : 0;
        Console.WriteLine($"{backend}/{id} seed={Seed} native={outcome} hp=60->{player.Creature.CurrentHp} " +
            $"belt=[{string.Join(",", belt)}] route=[{route}] nativeCredit={credit} " +
            $"nativeV={credit - spend} solverCredit={result?.Snapshot.PotionInventoryCreditHp} drinks={result?.ExplicitPotionCount} " +
            $"spendCenti={result?.ComparisonQuality?.NetPotionOpportunityCostCenti}");
        Require(outcome == HotCombatOutcome.Victory && player.Creature.CurrentHp == 60, "Expected native turn-one victory at 60 HP.");
        Require(sozu ? belt[0] == (drink ? null : Fortifier) && belt[1] == null
            : belt.All(p => p != null) && (drink || belt[0] == Fortifier), "Native belt disagrees with the expected generation.");
        if (fullHealth)
            Require(credit - spend == (drink ? 22 : 14), $"Expected full-health net value {(drink ? 22 : 14)} HP.");
        if (result != null)
        {
            Require(result.Snapshot.AllEnemiesDead && result.Snapshot.PlayerHp == 60 && result.CombatEndedTurn == 1,
                "Solver terminal disagrees with native.");
            Require(drankFortifier == drink && result.ExplicitPotionCount == (drink ? 1 : 0),
                $"Expected {(drink ? 1 : 0)} Fortifier use before Alchemize.");
            Require(result.Snapshot.PotionInventoryCreditHp == credit, $"Inventory credit should be {credit} HP.");
            Require(result.ComparisonQuality?.NetPotionOpportunityCostCenti == (drink && id != "force" ? price * 100 : 0),
                "Fortifier should be charged once at the configured optional price, or zero if forced.");
        }
    }

    private static SolverResult Solve(
        HarnessOptions options, string backend, string id, CombatState combat,
        PotionHpThresholds thresholds, PotionSlotDirective[] directives, SolverPotionPolicy potionPolicy = SolverPotionPolicy.Smart)
    {
        var settings = SolverSettings.Capture() with
        {
            PredictPotionReward = false,
            PotionPolicy = potionPolicy,
            PotionThresholds = thresholds,
            StopAtAcceptableBattleHpLoss = false,
        };
        SearchPolicySnapshot policy = SolverController.CaptureSearchPolicy(settings, combat, includeTurnSetup: false,
            theftPolicy: SolverController.ResolveTheftPolicy(combat)) with
        {
            Profile = ModRuntime.ResolveProfile(options), FixedBudget = true,
            BudgetOverrideMilliseconds = options.BudgetMilliseconds, MaxDegreeOfParallelism = options.MaxDegreeOfParallelism,
            PotionStrategy = new(settings.PotionPolicy, directives) { Thresholds = thresholds },
        };
        CombatRootSnapshot root = CombatRootSnapshot.Capture(combat, predictPotionReward: false, potionThresholds: thresholds);
        SolverDisplayNames names = SolverDisplayNames.Capture(combat);
        BattleDamageSnapshot damage = BattleDamageTracker.Observe(combat);
        return backend == "rust"
            ? OfflineRustSearch.Run(id, combat, root, names, damage, settings, policy)
            : HotSearchCoordinator.Solve(root, names, damage, policy, CancellationToken.None, null);
    }

    private static (HotCombatOutcome Outcome, string Route) Replay(MainLoopContext loop, CombatState combat, SolverResult result)
    {
        Player player = LocalContext.GetMe(combat)!;
        HotCombatOutcome outcome = HotCombatOutcome.Ongoing;
        foreach (PlanAction action in result.BestNode.Actions)
        {
            Creature? target = combat.GetCreature(action.TargetCombatId);
            RealCombatAction native = action.Kind switch
            {
                PlanActionKind.PlayCard => RealCombatAction.PlayCard(
                    player.PlayerCombatState!.Hand.Cards.First(c => c.Id.Entry == action.CardId), target),
                PlanActionKind.UsePotion when player.GetPotionAtSlotIndex(action.PotionSlot) is { } potion
                    && potion.Id.Entry == action.PotionId => RealCombatAction.UsePotion(potion, target),
                PlanActionKind.EndTurn => RealCombatAction.EndTurn(),
                _ => throw new InvalidOperationException($"Native replay cannot execute {action}."),
            };
            var selector = new PlanDrivenCardSelector(action.GetActionChoicesInExecutionOrder().ToArray());
            using (RunManager.Instance.CardSelectorStack.PushSelector(player, selector))
                outcome = RealCombatDriver.RunRealCombatAction(loop, combat, native, externalErrorProbe: () => selector.LastError);
            if (selector.LastError is { } error)
                throw error;
        }
        return (outcome, string.Join(" -> ", result.BestNode.Actions.Select(a => $"T{a.Turn}:" + (a.Kind switch
        {
            PlanActionKind.PlayCard => a.CardId,
            PlanActionKind.UsePotion => a.PotionId,
            _ => a.Kind.ToString(),
        }))));
    }

    private static HotCombatOutcome RunAction(MainLoopContext loop, CombatState combat, RealCombatAction action)
        => RealCombatDriver.RunRealCombatAction(loop, combat, action);

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
