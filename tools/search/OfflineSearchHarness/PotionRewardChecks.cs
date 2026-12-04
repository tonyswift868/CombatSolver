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

    public static int Run(string[] args)
    {
        if (args.Length != 3 || !int.TryParse(args[0], out int dop) || dop < 1 || args[1] is not ("managed" or "rust"))
            throw new ArgumentException("Use --verify-potion-rewards <dop> <managed|rust> <output-directory>.");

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

        int failures = 0;
        foreach (var (id, slots, reward, expectedClaim) in new (string, int, string?, string?[])[]
        {
            ("full-flex", 2, Flex, [Block, Power]),
            ("full-no-drop", 2, null, [Block, Power]),
            ("open-flex", 3, Flex, [Block, Power, Flex]),
            ("full-fruit-juice", 2, FruitJuice, [FruitJuice, Power]),
        })
        {
            try
            {
                RunCase(loop, options, args[1] == "rust", id, slots, reward, expectedClaim);
                Console.WriteLine($"PASS {id}");
            }
            catch (Exception error)
            {
                failures++;
                Console.Error.WriteLine($"FAIL {id}: {error}");
            }
            finally
            {
                RealCombatDriver.CleanupActiveRun();
                BattleDamageTracker.Reset();
            }
        }
        return failures == 0 ? 0 : 1;
    }

    private static void RunCase(
        MainLoopContext loop, HarnessOptions options, bool rust, string id, int slots, string? expectedReward,
        string?[] expectedClaim)
    {
        CombatState combat = RealCombatDriver.StartCombat(loop, new CombatSetupSpec
        {
            CharacterId = "SILENT",
            EncounterId = "ENTOMANCER_ELITE",
            Seed = "Z9TYLHARZBDY",
            Ascension = 10,
            ActIndex = 2,
            ClearStarterDeck = true,
            ClearStarterRelics = true,
            Cards = [new(Strike)],
            PotionSlotCount = slots,
            Potions = [Block, Power],
        });
        Player player = LocalContext.GetMe(combat)!;
        Creature enemy = combat.Enemies.Single(e => e.IsAlive);
        enemy.SetCurrentHpInternal(1);
        int hp = player.Creature.CurrentHp;
        string?[] initialBelt = Belt(player);
        Require(initialBelt.SequenceEqual(slots == 2 ? [Block, Power] : [Block, Power, null]), "Fixture starting belt changed.");

        for (int i = 0; i < 2048; i++)
        {
            PotionRewardOutlook outlook = PotionRewardOutlook.Capture(player, combat, player.Relics);
            if (expectedReward == null ? outlook.Forecast == PotionRewardForecast.NoDrop
                : outlook.Forecast == PotionRewardForecast.Drop && outlook.ForecastPotionId == expectedReward)
                break;
            player.PlayerRng.Rewards.NextFloat();
        }
        CombatRootSnapshot root = CombatRootSnapshot.Capture(combat, predictPotionReward: true);
        Require(expectedReward == null ? root.PotionRewardOutlook.Forecast == PotionRewardForecast.NoDrop
            : root.PotionRewardOutlook.ForecastPotionId == expectedReward, "Fixture forecast changed.");
        SolverSettingsSnapshot settings = SolverSettings.Capture() with
        {
            PredictPotionReward = true,
            PotionPolicy = SolverPotionPolicy.Smart,
        };
        SearchPolicySnapshot policy = SolverController.CaptureSearchPolicy(
            settings, combat, includeTurnSetup: false, theftPolicy: SolverController.ResolveTheftPolicy(combat)) with
        {
            Profile = ModRuntime.ResolveProfile(options),
            FixedBudget = true,
            BudgetOverrideMilliseconds = options.BudgetMilliseconds,
            MaxDegreeOfParallelism = options.MaxDegreeOfParallelism,
        };
        BattleDamageSnapshot damage = BattleDamageTracker.Observe(combat);
        SolverDisplayNames names = SolverDisplayNames.Capture(combat);
        SolverResult result = rust
            ? OfflineRustSearch.Run(id, combat, root, names, damage, settings, policy)
            : HotSearchCoordinator.Solve(root, names, damage, policy, CancellationToken.None, null);
        IReadOnlyList<PlanAction> actions = result.BestNode.Actions;
        string route = string.Join(" → ", actions.Select(a => a.CardId ?? a.PotionId ?? a.Kind.ToString()));
        Require(result.Snapshot.AllEnemiesDead, $"Expected victory, got {result.BoundaryReason} via {route}.");
        HotCombatOutcome outcome = HotCombatOutcome.Ongoing;
        foreach (PlanAction action in actions)
        {
            RealCombatAction nativeAction = action.Kind switch
            {
                PlanActionKind.PlayCard when action.CardId == Strike =>
                    RealCombatAction.PlayCard(player.PlayerCombatState!.Hand.Cards.Single(c => c.Id.Entry == Strike), enemy),
                PlanActionKind.UsePotion => RealCombatAction.UsePotion(player.PotionSlots[action.PotionSlot]!, player.Creature),
                PlanActionKind.EndTurn => RealCombatAction.EndTurn(),
                _ => throw new InvalidOperationException($"Unexpected action in {route}."),
            };
            PlanDrivenCardSelector selector = new(action.GetActionChoicesInExecutionOrder().ToArray());
            using (RunManager.Instance.CardSelectorStack.PushSelector(player, selector))
                outcome = RealCombatDriver.RunRealCombatAction(loop, combat, nativeAction, externalErrorProbe: () => selector.LastError);
            if (selector.LastError is { } error)
                throw error;
        }
        Require(outcome == HotCombatOutcome.Victory && player.Creature.CurrentHp == hp, $"Native replay ended {outcome} at {player.Creature.CurrentHp} HP.");
        string?[] terminalBelt = Belt(player);

        var rewards = new RewardsSet(player).WithRewardsFromRoom(combat.RunState.CurrentRoom!);
        // shortcut: the CLR host can populate gold and potions. Include card UI when it runs with Godot.
        foreach (Reward item in rewards.Rewards.Where(item => item is GoldReward or PotionReward))
            item.Populate();
        PotionReward? reward = rewards.Rewards.OfType<PotionReward>().SingleOrDefault();
        Require(reward?.Potion?.Id.Entry == expectedReward, $"Native drop was {reward?.Potion?.Id.Entry ?? "none"}, expected {expectedReward ?? "none"}.");

        if (reward?.Potion is { } potion)
        {
            if (expectedReward == FruitJuice && player.PotionSlots.All(p => p != null))
            {
                var discard = PotionCmd.Discard(player.PotionSlots[0]!);
                loop.RunUntilCompleted(discard, TimeSpan.FromSeconds(10), "discarding the cheaper potion after combat");
            }
            var procure = PotionCmd.TryToProcure(potion, player);
            loop.RunUntilCompleted(procure, TimeSpan.FromSeconds(10), "claiming the potion reward");
            bool expectSuccess = expectedReward == FruitJuice || slots == 3 || terminalBelt.Contains(null);
            Require(procure.GetAwaiter().GetResult().success == expectSuccess, "Native procurement disagreed with available slots.");
        }
        string?[] claimedBelt = Belt(player);
        Console.WriteLine($"{id} route={route} hp={hp} terminal=[{string.Join(",", terminalBelt)}] drop={expectedReward ?? "none"} claimed=[{string.Join(",", claimedBelt)}] inventoryCredit={result.Snapshot.PotionInventoryCreditHp}");
        Require(actions.Count == 1 && actions[0].Kind == PlanActionKind.PlayCard && actions[0].CardId == Strike,
            $"Expected direct Strike, got {route}.");
        Require(terminalBelt.SequenceEqual(initialBelt) && claimedBelt.SequenceEqual(expectedClaim),
            $"Native belt did not match the expected combat and reward outcomes for {id}.");
    }

    private static string?[] Belt(Player player) => player.PotionSlots.Select(p => p?.Id.Entry).ToArray();

    private static void Require(bool condition, string detail)
    {
        if (!condition)
            throw new InvalidOperationException(detail);
    }
}
