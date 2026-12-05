using CombatSolver;
using CombatSolver.HotKernel;
using CombatSolver.HotSearch;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Runs;

namespace OfflineSearchHarness;

internal static class GeneratedPotionChecks
{
    private const string Brew = "ENTROPIC_BREW";
    private const string Block = "BLOCK_POTION";
    private const string Strike = "STRIKE_IRONCLAD";
    private const string Defend = "DEFEND_IRONCLAD";

    public static int Run(string[] args)
    {
        if (args is not [("managed" or "rust"), _, ..] || args.Length > 3)
            throw new ArgumentException("Use --verify-generated-potions <managed|rust> <mod-directory> [case-id].");
        string backend = args[0];
        if (backend == "rust")
            InCombatRustKernelBridge.ModDirectoryOverrideForTesting = Path.GetFullPath(args[1]);

        MainLoopContext loop = new();
        string workspace = Path.Combine(Path.GetTempPath(), "generated-potion-checks");
        HarnessOptions options = new()
        {
            Profile = "Medium", BudgetMilliseconds = 15_000, MaxDegreeOfParallelism = 1,
            WorkspaceDirectory = workspace, OutputDirectory = workspace,
        };
        GameBootstrap.EnsureBootstrapped(loop, options);
        (string Id, string Root, int Threshold, int StartingHp, int EnemyHp, int Loss, int Drinks, int Turn)[] cases =
        [
            ("F1-default", "F1", -1, 60, 12, 0, 2, 1),
            ("F1-low", "F1", 2, 60, 12, 0, 2, 1),
            ("F1-high", "F1", 25, 60, 12, 15, 1, 2),
            ("F2-high", "F2", 25, 60, 12, 6, 1, 2),
            ("F2-low", "F2", 2, 60, 12, 0, 2, 1),
            ("survival", "F2", 25, 1, 12, 0, 2, 1),
            ("no-waste", "F2", 2, 60, 9, 0, 1, 1),
        ];
        int failures = 0;
        foreach (var fixture in args.Length == 3 ? [cases.Single(c => c.Id == args[2])] : cases)
        {
            try
            {
                (CombatState combat, string seed, string generated) = StartAuthorRoot(
                    loop, fixture.Root, fixture.StartingHp, fixture.EnemyHp);
                SolverSettings.ApplyForTesting(new SolverSettingsData
                {
                    PerformanceMigrationVersion = SolverSettings.CurrentPerformanceMigrationVersion,
                    SearchTimeLimitSeconds = 15,
                    SearchMaxDegreeOfParallelism = 1,
                    StopAtAcceptableBattleHpLoss = fixture.Threshold < 0,
                    AcceptableBattleHpLoss = 0,
                    PotionPolicy = SolverPotionPolicy.Smart,
                    PotionDirectives =
                    [
                        new(0, Brew, SolverPotionDirective.Force),
                        new(1, Block, SolverPotionDirective.Disabled),
                        new(2, Block, SolverPotionDirective.Disabled),
                    ],
                    PotionHpThresholdOverrides = fixture.Threshold < 0 ? null : new() { [generated] = fixture.Threshold },
                    OnlineStatisticsEnabled = false,
                    SearchCompletionNotificationsEnabled = false,
                });
                SolverSettingsSnapshot settings = SolverSettings.Capture();
                SearchPolicySnapshot policy = SolverController.CaptureSearchPolicy(settings, combat, includeTurnSetup: false,
                    theftPolicy: SolverController.ResolveTheftPolicy(combat));
                BattleDamageTracker.Reset();
                BattleDamageSnapshot damage = BattleDamageTracker.Observe(combat);
                CombatRootSnapshot root = CombatRootSnapshot.Capture(combat);
                SolverDisplayNames names = SolverDisplayNames.Capture(combat);
                SolverResult result = backend == "rust"
                    ? OfflineRustSearch.Run(fixture.Id, combat, root, names, damage, settings, policy)
                    : HotSearchCoordinator.Solve(root, names, damage, policy, CancellationToken.None, null);

                var player = LocalContext.GetMe(combat)!;
                HotCombatOutcome outcome = HotCombatOutcome.Ongoing;
                foreach (PlanAction action in result.BestNode.Actions)
                {
                    Creature? target = combat.GetCreature(action.TargetCombatId);
                    RealCombatAction native = action.Kind switch
                    {
                        PlanActionKind.PlayCard => RealCombatAction.PlayCard(
                            player.PlayerCombatState!.Hand.Cards.Single(c => c.Id.Entry == action.CardId), target),
                        PlanActionKind.UsePotion when player.GetPotionAtSlotIndex(action.PotionSlot) is { } potion
                            && potion.Id.Entry == action.PotionId => RealCombatAction.UsePotion(potion, target),
                        PlanActionKind.EndTurn => RealCombatAction.EndTurn(),
                        _ => throw new InvalidOperationException($"Native replay cannot execute {action}."),
                    };
                    PlanDrivenCardSelector selector = new(action.GetActionChoicesInExecutionOrder().ToArray());
                    using (RunManager.Instance.CardSelectorStack.PushSelector(player, selector))
                        outcome = RealCombatDriver.RunRealCombatAction(loop, combat, native, externalErrorProbe: () => selector.LastError);
                    if (selector.LastError is { } error)
                        throw error;
                }

                int nativeLoss = fixture.StartingHp - player.Creature.CurrentHp;
                string?[] belt = player.PotionSlots.Select(p => p?.Id.Entry).ToArray();
                string route = string.Join(" -> ", result.BestNode.Actions.Select(a =>
                    $"T{a.Turn}:{a.Kind}:{a.CardId ?? a.PotionId}"));
                Console.WriteLine($"{backend}/{fixture.Id} seed={seed} generated={generated} threshold={fixture.Threshold} "
                    + $"native={outcome} hp={fixture.StartingHp}->{player.Creature.CurrentHp} loss={nativeLoss} "
                    + $"solverLoss={result.Snapshot.CumulativePlayerHpLost} drinks={result.ExplicitPotionCount} "
                    + $"turn={result.CombatEndedTurn} inventory={result.Snapshot.PotionInventoryCreditHp} "
                    + $"belt=[{string.Join(",", belt)}] route=[{route}]");
                if (outcome != HotCombatOutcome.Victory || !result.Snapshot.AllEnemiesDead
                    || nativeLoss != fixture.Loss || result.Snapshot.CumulativePlayerHpLost != nativeLoss
                    || result.ExplicitPotionCount != fixture.Drinks || result.CombatEndedTurn != fixture.Turn
                    || (belt[0] == generated) != (fixture.Drinks == 1))
                    throw new InvalidOperationException(
                        $"Expected native victory, loss={fixture.Loss}, drinks={fixture.Drinks}, turn={fixture.Turn}; see actual route above.");
            }
            catch (Exception error)
            {
                failures++;
                Console.Error.WriteLine($"FAIL {backend}/{fixture.Id}: {error}");
            }
            finally
            {
                RealCombatDriver.CleanupActiveRun();
                BattleDamageTracker.Reset();
            }
        }
        return failures == 0 ? 0 : 1;
    }

    private static (CombatState Combat, string Seed, string Generated) StartAuthorRoot(
        MainLoopContext loop, string rootId, int startingHp, int enemyHp)
    {
        bool f1 = rootId == "F1";
        for (int attempt = 0; attempt < (f1 ? 16 : 32); attempt++)
        {
            string seed = $"STRAT{rootId}_{attempt}";
            CombatState combat = RealCombatDriver.StartCombat(loop, new CombatSetupSpec
            {
                CharacterId = "IRONCLAD", EncounterId = "FUZZY_WURM_CRAWLER_WEAK", Seed = seed,
                ClearStarterDeck = true, ClearStarterRelics = true, Relics = ["REPTILE_TRINKET"],
                PlayerMaxHp = 80, PlayerHp = startingHp, PotionSlotCount = 3, Potions = [Brew, Block, Block],
                InitialPowers = [new("STRENGTH_POWER", f1 ? 16 : 2, OnPlayer: false, EnemyIndex: 0)],
                Cards = f1 ? [new(Strike), new(Defend)] : [new(Strike)],
            });
            Creature enemy = combat.Enemies.Single(e => e.IsAlive);
            enemy.SetCurrentHpInternal(12);
            HotRootBundle root = HotRootBuilder.BuildFromLive(combat);
            CombatHotState state = root.RootState;
            HotColdSidecar? cold = root.RootCold;
            var scratch = new HotExecScratch();
            HotStepResult brew = HotCombatEngine.Step(ref state, ref cold, root.Rules, scratch, HotAction.UsePotion(0, -1));
            if (!brew.Executed || brew.NeedsChoice || (state.CombatGeneratedPotionMask & 1) == 0)
                throw new InvalidOperationException($"Author root {seed} did not fill the Brew slot.");
            HotPotionDef def = root.Rules.Potions[state.Potions[0]];
            HotCustomPotionId id = HotPotionPolicy.ResolvePotionId(def);
            if (HotPotionPolicy.IsDefCombatUsable(def) && !PotionValuationRegistry.HasZeroCarryValue(id, def.Rarity)
                && !def.CanHealPlayer && id is not (HotCustomPotionId.EntropicBrew or HotCustomPotionId.FruitJuice
                    or HotCustomPotionId.BloodPotion or HotCustomPotionId.RegenPotion or HotCustomPotionId.Ambergris))
            {
                CombatHotState after = state;
                var used = HotCombatEngine.Step(ref after, ref cold, root.Rules, scratch,
                    HotAction.UsePotion(0, def.Target == TargetType.AnyEnemy ? 0 : -1));
                if (f1 || (!def.CanGenerateUnknown && used.Executed && !used.NeedsChoice
                    && after.TerminalOutcome == HotCombatOutcome.Ongoing
                    && after.Player.CurrentHp == state.Player.CurrentHp && after.Player.MaxHp == state.Player.MaxHp
                    && after.Player.Block == state.Player.Block && after.Enemies[0].Vital.CurrentHp == state.Enemies[0].Vital.CurrentHp
                    && HotCombatEngine.GetPowerAmountById(in after, root.Rules, 0, HotPowerId.StrengthPower) == 6))
                {
                    enemy.SetCurrentHpInternal(enemyHp);
                    return (combat, seed, def.Entry);
                }
            }
            RealCombatDriver.CleanupActiveRun();
        }
        throw new InvalidOperationException($"No author seed found for {rootId}.");
    }
}
