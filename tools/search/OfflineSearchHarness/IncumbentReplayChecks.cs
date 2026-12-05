using System.Reflection;
using System.Security.Cryptography;
using CombatSolver;
using CombatSolver.HotKernel;
using CombatSolver.HotSearch;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;

namespace OfflineSearchHarness;

internal static class IncumbentReplayChecks
{
    private const string Block = "BLOCK_POTION";
    private const string Dexterity = "DEXTERITY_POTION";
    private const string Fire = "FIRE_POTION";

    public static int Run(string outputDirectory)
    {
        Assembly solver = typeof(HotRouteIncumbentReplay).Assembly;
        string sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(solver.Location)));
        string? version = solver.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        Console.WriteLine($"INCUMBENT_SOLVER {sha256} {version}");

        MainLoopContext loop = new();
        HarnessOptions options = new()
        {
            Profile = "Medium",
            BudgetMilliseconds = 3_000,
            MaxDegreeOfParallelism = 1,
            WorkspaceDirectory = outputDirectory,
            OutputDirectory = outputDirectory,
        };
        GameBootstrap.EnsureBootstrapped(loop, options);

        Verify("force-original-slots", [Block, Dexterity], result: VerifyForce);
        Verify("disabled-original-step", [Block, Dexterity], result: VerifyDisabled);
        Verify("force-kills-prior-target", [Fire], result: VerifyDeadTarget);
        Verify("generated-slot-does-not-satisfy-force", [], result: VerifyGenerated, generated: true);
        return 0;

        void Verify(
            string label,
            string[] potions,
            Func<Fixture, SolverResult> result,
            bool generated = false)
        {
            try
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
                    Cards = generated ? [new("ALCHEMIZE"), new("STRIKE_SILENT")] : [new("STRIKE_SILENT")],
                    PotionSlotCount = generated ? 1 : potions.Length,
                    Potions = potions,
                });
                combat.Enemies.Single(enemy => enemy.IsAlive).SetCurrentHpInternal(1);
                CapturedHotRoot? prebuilt = null;
                string? generatedPotion = null;
                if (generated)
                {
                    var player = LocalContext.GetMe(combat)!;
                    Require(player.GetPotionAtSlotIndex(0) is null, "Generated potion slot must start empty.");
                    var alchemize = player.PlayerCombatState!.Hand.Cards.Single(card => card.Id.Entry == "ALCHEMIZE");
                    Require(RealCombatDriver.RunRealCombatAction(loop, combat, RealCombatAction.PlayCard(alchemize, null))
                        == HotCombatOutcome.Ongoing, "Native Alchemize must leave combat in progress.");
                    generatedPotion = player.GetPotionAtSlotIndex(0)?.Id.Entry;
                    Require(generatedPotion is not null, "Native Alchemize did not fill slot zero.");
                    // Native capture treats carried potions as a new root. Keep the provenance just witnessed.
                    CapturedHotRoot captured = CombatRootSnapshot.CaptureHotRoot(combat);
                    CombatHotState state = captured.HotRoot.RootState;
                    state.CombatGeneratedPotionMask = 1;
                    HotRootBundle bundle = captured.HotRoot with { RootState = state };
                    prebuilt = captured with
                    {
                        HotRoot = bundle,
                        ContinuationStamp = ContinuationStamp.CaptureFromHot(in state, bundle.RootCold, bundle.Rules),
                    };
                }
                CombatRootSnapshot root = CombatRootSnapshot.Capture(combat, prebuiltRoot: prebuilt);
                SearchPolicySnapshot policy = SolverController.CaptureSearchPolicy(
                    SolverSettings.Capture(), combat, includeTurnSetup: false, theftPolicy: null) with
                {
                    Profile = ModRuntime.ResolveProfile(options),
                    MaxDegreeOfParallelism = 1,
                    FixedBudget = true,
                    BudgetOverrideMilliseconds = options.BudgetMilliseconds,
                };
                var fixture = new Fixture(root, SolverDisplayNames.Capture(combat), BattleDamageTracker.Observe(combat), policy, generatedPotion);
                SolverResult verified = result(fixture);
                ExecuteNatively(loop, combat, verified);
                if (generatedPotion is not null)
                    Console.WriteLine($"NATIVE_ALCHEMIZE slot=0 potion={generatedPotion}");
                Console.WriteLine($"PASS incumbent replay {label} hp_lost={verified.ProjectedBattleHpLost} actions={verified.BestNode.ActionCount} potions={verified.ExplicitPotionCount}");
            }
            finally
            {
                RealCombatDriver.CleanupActiveRun();
                BattleDamageTracker.Reset();
            }
        }
    }

    private static SolverResult VerifyForce(Fixture fixture)
    {
        SolverResult prior = fixture.Solve(SolverPotionPolicy.Disabled);
        Require(prior.BestNode.Actions.Count == 1 && prior.BestNode.Actions[0].Kind == PlanActionKind.PlayCard,
            "Fixture should have a complete potion-free Strike win.");
        SearchPolicySnapshot policy = fixture.PolicyWith(SolverPotionPolicy.Smart,
            new(0, Block, SolverPotionDirective.Force), new(1, Dexterity, SolverPotionDirective.Force));
        Require(fixture.Replay(policy, prior, out HotRouteIncumbent? repaired) && repaired != null,
            "Two legal zero-loss Force insertions could not be replayed.");
        Require(repaired!.Key.PotionMask == 0b11 && repaired.Key.ExplicitPotionCount == 2
            && repaired.Key.NetPotionOpportunityCostCenti == 0
            && repaired.Result.ProjectedBattleHpLost == prior.ProjectedBattleHpLost,
            "Force repair recorded incorrect potion provenance, cost or battle loss.");
        return repaired.Result;
    }

    private static SolverResult VerifyDisabled(Fixture fixture)
    {
        SolverResult forced = VerifyForce(fixture);
        SearchPolicySnapshot policy = fixture.PolicyWith(SolverPotionPolicy.Smart,
            new(0, Block, SolverPotionDirective.Disabled), new(1, Dexterity, SolverPotionDirective.Force));
        Require(fixture.Replay(policy, forced, out HotRouteIncumbent? repaired) && repaired != null,
            "Disabling an unnecessary original potion should leave a replayable win.");
        Require(repaired!.Key.PotionMask == 0b10 && repaired.Key.ExplicitPotionCount == 1
            && repaired.Result.ProjectedBattleHpLost == forced.ProjectedBattleHpLost
            && repaired.Result.BestNode.Actions.All(action => action.PotionSlot != 0),
            "Disabled repair removed the wrong action or worsened battle loss.");
        return repaired.Result;
    }

    private static SolverResult VerifyDeadTarget(Fixture fixture)
    {
        SolverResult prior = fixture.Solve(SolverPotionPolicy.Disabled);
        Require(prior.BestNode.Actions.Count == 1 && prior.BestNode.Actions[0].TargetCombatId.HasValue,
            "Fixture should have a single action targeting the live enemy.");
        var force = new PotionSlotDirective(0, Fire, SolverPotionDirective.Force);
        SearchPolicySnapshot policy = fixture.PolicyWith(SolverPotionPolicy.Smart, force);
        Require(!fixture.Replay(policy, prior, out _),
            "Fire Potion ended combat before the original targeted action, yet the route was accepted.");
        SolverResult fallback = fixture.Solve(SolverPotionPolicy.Smart, force);
        Require(fallback.BestNode.Actions is [ { Kind: PlanActionKind.UsePotion, PotionSlot: 0 } ],
            "Fresh search should find the one-step Fire Potion victory.");
        return fallback;
    }

    private static SolverResult VerifyGenerated(Fixture fixture)
    {
        SolverResult prior = fixture.Solve(SolverPotionPolicy.RequireAtLeastOne);
        Require(prior.BestNode.Actions.Any(action => action.Kind == PlanActionKind.UsePotion && action.PotionSlot == 0),
            "Fixture must establish a prior win that uses the generated potion.");
        SearchPolicySnapshot policy = fixture.PolicyWith(SolverPotionPolicy.Smart,
            new PotionSlotDirective(0, fixture.GeneratedPotion!, SolverPotionDirective.Force));
        Require(!fixture.Replay(policy, prior, out _),
            "A generated potion satisfied an original-slot Force directive.");
        return prior;
    }

    private static void ExecuteNatively(MainLoopContext loop, CombatState combat, SolverResult result)
    {
        var player = LocalContext.GetMe(combat)!;
        HotCombatOutcome outcome = HotCombatOutcome.Ongoing;
        foreach (PlanAction step in result.BestNode.Actions)
        {
            Require(outcome == HotCombatOutcome.Ongoing, "Repair has a trailing action after native combat ended.");
            var target = combat.GetCreature(step.TargetCombatId);
            RealCombatAction action = step.Kind == PlanActionKind.UsePotion
                ? RealCombatAction.UsePotion(player.GetPotionAtSlotIndex(step.PotionSlot)!, target)
                : RealCombatAction.PlayCard(
                    SolverController.FindCardForDeployment(player.PlayerCombatState!.Hand.Cards.ToList(), step), target);
            outcome = RealCombatDriver.RunRealCombatAction(loop, combat, action);
            if (step.Kind == PlanActionKind.UsePotion)
                Require(player.GetPotionAtSlotIndex(step.PotionSlot) == null, "Native potion step did not consume its original slot.");
        }
        Require(outcome == HotCombatOutcome.Victory
            && BattleDamageTracker.Observe(combat).HpLostSoFar == result.ProjectedBattleHpLost,
            "Native victory or battle loss diverged from the repaired result.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed record Fixture(CombatRootSnapshot Root, SolverDisplayNames Names, BattleDamageSnapshot Damage, SearchPolicySnapshot Policy,
        string? GeneratedPotion)
    {
        public SearchPolicySnapshot PolicyWith(SolverPotionPolicy mode, params PotionSlotDirective[] directives)
            => Policy with { PotionPolicy = mode, PotionStrategy = new PotionStrategySnapshot(mode, directives) };

        public SolverResult Solve(SolverPotionPolicy mode, params PotionSlotDirective[] directives)
        {
            SolverResult result = HotSearchCoordinator.Solve(Root, Names, Damage, PolicyWith(mode, directives), CancellationToken.None, null);
            Require(result.CombatEndedTurn.HasValue && result.Snapshot.AllEnemiesDead, "Fixture did not produce a complete victory.");
            return result;
        }

        public bool Replay(SearchPolicySnapshot policy, SolverResult prior, out HotRouteIncumbent? replayed)
            => HotRouteIncumbentReplay.TryReplay(Root, Names, Damage, policy, prior, CancellationToken.None, out replayed);
    }
}
