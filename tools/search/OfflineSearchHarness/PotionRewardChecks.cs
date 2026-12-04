using CombatSolver;
using CombatSolver.HotKernel;
using CombatSolver.HotSearch;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;

namespace OfflineSearchHarness;

internal static class PotionRewardChecks
{
    private const string Strike = "STRIKE_SILENT";
    private const string Block = "BLOCK_POTION";
    private const string Power = "POWER_POTION";
    private const string Flex = "FLEX_POTION";
    private const string FruitJuice = "FRUIT_JUICE";
    private const string Fire = "FIRE_POTION";
    private const string Fairy = "FAIRY_IN_A_BOTTLE";
    private const string Alchemize = "ALCHEMIZE";

    private sealed record Fixture(string Id, string? Reward, string?[] TerminalBelt, string?[] ClaimedBelt)
    {
        public string Encounter { get; init; } = "ENTOMANCER_ELITE";
        public string Card { get; init; } = Strike;
        public string[] Potions { get; init; } = [Block, Power];
        public string[] Relics { get; init; } = [];
        public string[] ExpectedActions { get; init; } = [Strike];
        public int EnemyHp { get; init; } = 1;
        public int ActIndex { get; init; } = 2;
        public int? PlayerHp { get; init; }
        public int? PlayerMaxHp { get; init; }
        public int? ExpectedHp { get; init; }
        public bool PredictReward { get; init; } = true;
        public bool ProcureBlocked { get; init; }
        public bool FinalBoss { get; init; }
        public bool ExpectGenerated { get; init; }
        public int? DiscardSlot { get; init; }
        public int? BlockCostOverride { get; init; }
        public int InventoryCredit { get; init; }
        public int DeathSaves { get; init; }
        public SolverPotionPolicy DefaultPolicy { get; init; } = SolverPotionPolicy.Smart;
        public PotionSlotDirective[] Directives { get; init; } = [];
    }

    public static int Run(string[] args)
    {
        if (args.Length is < 3 or > 5 || !int.TryParse(args[0], out int dop) || dop < 1
            || args[1] is not ("managed" or "rust") || (args.Length >= 4 && args[3] != "--edges"))
            throw new ArgumentException("Use --verify-potion-rewards <dop> <managed|rust> <output-directory> [--edges [case-id]].");

        MainLoopContext loop = new();
        HarnessOptions options = new()
        {
            Profile = "Medium",
            BudgetMilliseconds = 15_000,
            MaxDegreeOfParallelism = dop,
            PotionPolicy = "Smart",
            StopAtZeroLoss = true,
            WorkspaceDirectory = args[2],
            OutputDirectory = args[2],
        };
        GameBootstrap.EnsureBootstrapped(loop, options);

        Fixture[] fixtures = args.Length == 3
            ?
            [
                new("full-flex", Flex, [Block, Power], [Block, Power]),
                new("full-no-drop", null, [Block, Power], [Block, Power]),
                new("open-flex", Flex, [Block, Power, null], [Block, Power, Flex]),
                new("full-fruit-juice", FruitJuice, [Block, Power], [FruitJuice, Power]) { DiscardSlot = 0 },
            ]
            :
            [
                new("paid-fire", Flex, [null, Power], [Flex, Power])
                {
                    EnemyHp = 20, PlayerHp = 1, Potions = [Fire, Power], InventoryCredit = 9,
                    ExpectedActions = ["UsePotion@0"], Directives = [new(1, Power, SolverPotionDirective.Disabled)],
                },
                new("force-block", FruitJuice, [null, Power], [FruitJuice, Power])
                {
                    InventoryCredit = 9, ExpectedActions = ["UsePotion@0", Strike],
                    Directives = [new(0, Block, SolverPotionDirective.Force)],
                },
                new("automatic-fairy", Flex, [null, Power], [Flex, Power])
                {
                    EnemyHp = 12, PlayerHp = 1, Potions = [Fairy, Power], Encounter = "FUZZY_WURM_CRAWLER_WEAK",
                    DeathSaves = 1, InventoryCredit = 9, ExpectedActions = [Strike, "EndTurn", Strike],
                    Directives = [new(1, Power, SolverPotionDirective.Disabled)],
                },
                new("generated-at-capacity", FruitJuice, [Block, Power], [FruitJuice, Power])
                {
                    EnemyHp = 3, Card = Alchemize, Relics = ["CHARONS_ASHES"], DiscardSlot = 0,
                    ExpectedActions = [Alchemize], DefaultPolicy = SolverPotionPolicy.Disabled,
                },
                new("generated-fills-slot", FruitJuice, [Block, null], [FruitJuice, null])
                {
                    EnemyHp = 3, Card = Alchemize, Relics = ["CHARONS_ASHES"], DiscardSlot = 0,
                    ExpectedActions = [Alchemize], Potions = [Block], ExpectGenerated = true,
                    DefaultPolicy = SolverPotionPolicy.Disabled,
                },
                new("sozu", FruitJuice, [Block, Power, null], [Block, Power, null])
                {
                    Relics = ["SOZU"], ProcureBlocked = true,
                },
                new("white-beast-statue", FruitJuice, [Block, Power], [FruitJuice, Power])
                {
                    Relics = ["WHITE_BEAST_STATUE"], DiscardSlot = 0,
                },
                new("white-beast-without-forecast", Flex, [Block, Power], [Block, Power])
                {
                    Relics = ["WHITE_BEAST_STATUE"], PredictReward = false, BlockCostOverride = 2,
                },
                new("final-boss", null, [Block, Power], [Block, Power])
                {
                    Encounter = "AEONGLASS_BOSS", Relics = ["WHITE_BEAST_STATUE"], FinalBoss = true,
                },
                new("discounted-block", FruitJuice, [Block, Power], [FruitJuice, Power])
                {
                    BlockCostOverride = 2, DiscardSlot = 0,
                },
                new("forced-discounted-block", FruitJuice, [null, Power], [FruitJuice, Power])
                {
                    BlockCostOverride = 2, InventoryCredit = 2, ExpectedActions = ["UsePotion@0", Strike],
                    Directives = [new(0, Block, SolverPotionDirective.Force)],
                },
                new("ambergris-carried", FruitJuice, ["AMBERGRIS", Power], ["AMBERGRIS", FruitJuice])
                {
                    Potions = ["AMBERGRIS", Power], DiscardSlot = 1,
                },
                new("ambergris-spent", FruitJuice, [null], [FruitJuice])
                {
                    Potions = ["AMBERGRIS"], PlayerHp = 10, PlayerMaxHp = 80, ExpectedHp = 50,
                    InventoryCredit = 16, ExpectedActions = ["UsePotion@0", Strike],
                    Directives = [new(0, "AMBERGRIS", SolverPotionDirective.Force)],
                },
                new("act-clear", FruitJuice, [Block, Power], [FruitJuice, Power])
                {
                    Encounter = "AEONGLASS_BOSS", ActIndex = 1, Relics = ["WHITE_BEAST_STATUE"], DiscardSlot = 0,
                },
            ];
        if (args.Length == 5)
            fixtures = [fixtures.Single(fixture => fixture.Id == args[4])];
        int failures = 0;
        foreach (Fixture fixture in fixtures)
        {
            try
            {
                RunCase(loop, options, args[1] == "rust", fixture);
                Console.WriteLine($"PASS {fixture.Id}");
            }
            catch (Exception error)
            {
                failures++;
                Console.Error.WriteLine($"FAIL {fixture.Id}: {error}");
            }
            finally
            {
                RealCombatDriver.CleanupActiveRun();
                BattleDamageTracker.Reset();
            }
        }
        return failures == 0 ? 0 : 1;
    }

    private static void RunCase(MainLoopContext loop, HarnessOptions options, bool rust, Fixture fixture)
    {
        int slots = fixture.TerminalBelt.Length;
        CombatState combat = RealCombatDriver.StartCombat(loop, new CombatSetupSpec
        {
            CharacterId = "SILENT",
            EncounterId = fixture.Encounter,
            Boss2EncounterId = fixture.FinalBoss ? fixture.Encounter : null,
            Seed = "Z9TYLHARZBDY",
            Ascension = 10,
            ActIndex = fixture.ActIndex,
            ClearStarterDeck = true,
            ClearStarterRelics = true,
            Cards = [new(fixture.Card)],
            PotionSlotCount = slots,
            Potions = fixture.Potions,
            Relics = fixture.Relics,
            PlayerHp = fixture.PlayerHp,
            PlayerMaxHp = fixture.PlayerMaxHp,
        });
        Player player = LocalContext.GetMe(combat)!;
        Creature enemy = combat.Enemies.Single(e => e.IsAlive);
        enemy.SetCurrentHpInternal(fixture.EnemyHp);
        int hp = player.Creature.CurrentHp;
        string?[] initialBelt = Belt(player);
        Require(initialBelt.SequenceEqual(fixture.Potions.Concat(new string?[slots - fixture.Potions.Length])),
            "Fixture starting belt changed.");

        PotionHpThresholds thresholds = fixture.BlockCostOverride is int blockCost
            ? PotionHpThresholds.Default.WithOverride(Block, blockCost) : PotionHpThresholds.Default;
        bool MatchesForecast(PotionRewardOutlook outlook) => fixture.FinalBoss
            ? outlook.Forecast == PotionRewardForecast.NoRewards
            : fixture.Reward == null ? outlook.Forecast == PotionRewardForecast.NoDrop
            : outlook.Forecast == PotionRewardForecast.Drop && outlook.ForecastPotionId == fixture.Reward;
        for (int i = 0; i < 2048 && !MatchesForecast(PotionRewardOutlook.Capture(player, combat, player.Relics, thresholds)); i++)
        {
            player.PlayerRng.Rewards.NextFloat();
        }
        PotionRewardOutlook nativeOutlook = PotionRewardOutlook.Capture(player, combat, player.Relics, thresholds);
        Require(MatchesForecast(nativeOutlook), $"Fixture reward setup changed: {nativeOutlook}.");
        CombatRootSnapshot root = CombatRootSnapshot.Capture(combat, predictPotionReward: fixture.PredictReward, potionThresholds: thresholds);
        Require(fixture.PredictReward ? root.PotionRewardOutlook == nativeOutlook : !root.PotionRewardOutlook.Enabled,
            $"Fixture forecast changed: {root.PotionRewardOutlook}.");
        if (fixture.FinalBoss)
            Require(root.BossHpRelief == BossHpRelief.RunEnding, "Fixture does not end the run.");
        if (fixture.ActIndex == 1 && fixture.Encounter == "AEONGLASS_BOSS")
            Require(root.BossHpRelief == BossHpRelief.ActClearHeal, "Fixture is not an act-clearing boss.");
        if (fixture.Relics.Contains("WHITE_BEAST_STATUE") && !fixture.FinalBoss)
            Require(nativeOutlook.DropChance == 1f, "White Beast Statue should guarantee the drop.");
        SolverSettingsSnapshot settings = SolverSettings.Capture() with
        {
            PredictPotionReward = fixture.PredictReward,
            PotionPolicy = fixture.DefaultPolicy,
            PotionThresholds = thresholds,
        };
        SearchPolicySnapshot policy = SolverController.CaptureSearchPolicy(
            settings, combat, includeTurnSetup: false, theftPolicy: SolverController.ResolveTheftPolicy(combat)) with
        {
            Profile = ModRuntime.ResolveProfile(options),
            FixedBudget = true,
            BudgetOverrideMilliseconds = options.BudgetMilliseconds,
            MaxDegreeOfParallelism = options.MaxDegreeOfParallelism,
            PotionStrategy = new(fixture.DefaultPolicy, fixture.Directives) { Thresholds = thresholds },
        };
        BattleDamageSnapshot damage = BattleDamageTracker.Observe(combat);
        SolverDisplayNames names = SolverDisplayNames.Capture(combat);
        SolverResult result = rust
            ? OfflineRustSearch.Run(fixture.Id, combat, root, names, damage, settings, policy)
            : HotSearchCoordinator.Solve(root, names, damage, policy, CancellationToken.None, null);
        IReadOnlyList<PlanAction> actions = result.BestNode.Actions;
        string[] route = actions.Select(a => a.Kind switch
        {
            PlanActionKind.PlayCard => a.CardId,
            PlanActionKind.UsePotion => $"UsePotion@{a.PotionSlot}",
            _ => a.Kind.ToString(),
        }).ToArray();
        string description = string.Join(" -> ", route);
        Require(result.Snapshot.AllEnemiesDead, $"Expected victory, got {result.BoundaryReason} via {description}.");
        HotCombatOutcome outcome = HotCombatOutcome.Ongoing;
        foreach (PlanAction action in actions)
        {
            RealCombatAction nativeAction = action.Kind switch
            {
                PlanActionKind.PlayCard when action.CardId == fixture.Card =>
                    RealCombatAction.PlayCard(player.PlayerCombatState!.Hand.Cards.Single(c => c.Id.Entry == fixture.Card),
                        fixture.Card == Alchemize ? null : enemy),
                PlanActionKind.UsePotion => RealCombatAction.UsePotion(player.PotionSlots[action.PotionSlot]!,
                    player.PotionSlots[action.PotionSlot]!.Id.Entry == Fire ? enemy : player.Creature),
                PlanActionKind.EndTurn => RealCombatAction.EndTurn(),
                _ => throw new InvalidOperationException($"Unexpected action in {description}."),
            };
            PlanDrivenCardSelector selector = new(action.GetActionChoicesInExecutionOrder().ToArray());
            using (RunManager.Instance.CardSelectorStack.PushSelector(player, selector))
                outcome = RealCombatDriver.RunRealCombatAction(loop, combat, nativeAction, externalErrorProbe: () => selector.LastError);
            if (selector.LastError is { } error)
                throw error;
        }
        Require(outcome == HotCombatOutcome.Victory && player.Creature.CurrentHp == result.Snapshot.PlayerHp,
            $"Native replay ended {outcome} at {player.Creature.CurrentHp} HP, solver predicted {result.Snapshot.PlayerHp} HP.");
        if (fixture.DeathSaves == 0)
            Require(player.Creature.CurrentHp == (fixture.ExpectedHp ?? hp), "Native end HP differed from the fixture.");
        string?[] terminalBelt = Belt(player);

        var rewards = new RewardsSet(player).WithRewardsFromRoom(combat.RunState.CurrentRoom!);
        // shortcut: the CLR host can populate gold and potions. Include card UI when it runs with Godot.
        foreach (Reward item in rewards.Rewards.Where(item => item is GoldReward or PotionReward))
            item.Populate();
        PotionReward? reward = rewards.Rewards.OfType<PotionReward>().SingleOrDefault();
        Require(reward?.Potion?.Id.Entry == fixture.Reward,
            $"Native drop was {reward?.Potion?.Id.Entry ?? "none"}, expected {fixture.Reward ?? "none"}.");

        if (reward?.Potion is { } potion)
        {
            if (fixture.DiscardSlot is int discardSlot && player.PotionSlots.All(p => p != null))
            {
                var discard = PotionCmd.Discard(player.PotionSlots[discardSlot]!);
                loop.RunUntilCompleted(discard, TimeSpan.FromSeconds(10), "discarding the cheaper potion after combat");
            }
            bool expectSuccess = !fixture.ProcureBlocked && player.PotionSlots.Any(p => p == null);
            var procure = PotionCmd.TryToProcure(potion, player);
            loop.RunUntilCompleted(procure, TimeSpan.FromSeconds(10), "claiming the potion reward");
            Require(procure.GetAwaiter().GetResult().success == expectSuccess, "Native procurement disagreed with available slots.");
        }
        string?[] claimedBelt = Belt(player);
        int expectedCredit = fixture.InventoryCredit;
        string?[] expectedTerminal = fixture.TerminalBelt;
        string?[] expectedClaim = fixture.ClaimedBelt;
        if (fixture.ExpectGenerated)
        {
            string generated = terminalBelt[1] ?? throw new InvalidOperationException("Alchemize did not fill the empty potion slot.");
            int generatedCarry = PotionValuationRegistry.DefaultCarryHp(HotPotionCatalog.FindByEntry(generated), player.Creature.MaxHp);
            Require(generatedCarry >= 9, $"Generated potion {generated} was cheaper than Block Potion.");
            expectedTerminal = [Block, generated];
            expectedClaim = [FruitJuice, generated];
            expectedCredit = generatedCarry - 9;
        }
        Console.WriteLine($"{fixture.Id} route={description} hp={hp}->{player.Creature.CurrentHp} turn={result.CombatEndedTurn} "
            + $"terminal=[{string.Join(",", terminalBelt)}] drop={fixture.Reward ?? "none"} claimed=[{string.Join(",", claimedBelt)}] "
            + $"inventoryCredit={result.Snapshot.PotionInventoryCreditHp} deathSaves={result.Snapshot.DeathSaveUseCount}");
        Require(route.SequenceEqual(fixture.ExpectedActions),
            $"Expected {string.Join(" -> ", fixture.ExpectedActions)}, got {description}.");
        Require(terminalBelt.SequenceEqual(expectedTerminal) && claimedBelt.SequenceEqual(expectedClaim),
            $"Native belt did not match the expected combat and reward outcomes for {fixture.Id}.");
        Require(result.Snapshot.PotionInventoryCreditHp == expectedCredit,
            $"Inventory credit was {result.Snapshot.PotionInventoryCreditHp}, expected {expectedCredit}.");
        Require(result.Snapshot.DeathSaveUseCount == fixture.DeathSaves, "Death-save count disagreed with the fixture.");
    }

    private static string?[] Belt(Player player) => player.PotionSlots.Select(p => p?.Id.Entry).ToArray();

    private static void Require(bool condition, string detail)
    {
        if (!condition)
            throw new InvalidOperationException(detail);
    }
}
