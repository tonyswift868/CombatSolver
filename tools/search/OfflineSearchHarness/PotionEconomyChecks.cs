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
        try
        {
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

    private static void CheckBelt(MainLoopContext loop, HarnessOptions options, string backend, string id)
    {
        if (id is not ("burst" or "keep" or "sozu" or "force" or "free"))
            throw new ArgumentException($"Unknown potion economy case {id}.");
        bool sozu = id is "sozu" or "force";
        bool drink = id is "burst" or "force" or "free";
        int price = id switch { "keep" => 100, "free" => 0, _ => 1 };
        CombatState combat = RealCombatDriver.StartCombat(loop, new CombatSetupSpec
        {
            CharacterId = "SILENT", EncounterId = "FUZZY_WURM_CRAWLER_WEAK", Seed = Seed,
            ClearStarterDeck = true, ClearStarterRelics = true, PlayerHp = 60, PlayerMaxHp = 80,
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
            id == "force" ? [new(0, Fortifier, SolverPotionDirective.Force)] : []);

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
        Console.WriteLine($"{backend}/{id} seed={Seed} native={outcome} hp=60->{player.Creature.CurrentHp} " +
            $"belt=[{string.Join(",", belt)}] route=[{route}] nativeCredit={credit} " +
            $"solverCredit={result?.Snapshot.PotionInventoryCreditHp} drinks={result?.ExplicitPotionCount} " +
            $"spendCenti={result?.ComparisonQuality?.NetPotionOpportunityCostCenti}");
        Require(outcome == HotCombatOutcome.Victory && player.Creature.CurrentHp == 60, "Expected native turn-one victory at 60 HP.");
        Require(sozu ? belt[0] == (drink ? null : Fortifier) && belt[1] == null
            : belt.All(p => p != null) && (drink || belt[0] == Fortifier), "Native belt disagrees with the expected generation.");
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
        PotionHpThresholds thresholds, PotionSlotDirective[] directives)
    {
        var settings = SolverSettings.Capture() with
        {
            PredictPotionReward = false,
            PotionPolicy = SolverPotionPolicy.Smart,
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
