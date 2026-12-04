using CombatSolver.HotKernel;
using CombatSolver.HotSearch;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;

namespace OfflineSearchHarness;

internal static class TerminalShivCheck
{
    private static readonly List<CardModel> Generated = [];

    private static void Track(CardModel card)
    {
        if (card.Id.Entry == "SHIV")
            Generated.Add(card);
    }

    public static int Run()
    {
        var loop = new MainLoopContext();
        GameBootstrap.EnsureBootstrapped(loop);
        var generatedHook = AccessTools.DeclaredMethod(typeof(Hook), "AfterCardGeneratedForCombat");
        GameBootstrap.Harmony.Patch(generatedHook, prefix: new HarmonyMethod(typeof(TerminalShivCheck), nameof(Track)));
        try
        {
            var combat = RealCombatDriver.StartCombat(loop, new CombatSetupSpec
            {
                CharacterId = "SILENT", EncounterId = "KNIGHTS_ELITE",
                Seed = "SHIVENDING587", ActIndex = 2, ClearStarterRelics = true
            });
            var player = LocalContext.GetMe(combat)!;
            foreach (var enemy in combat.Enemies)
                enemy.SetCurrentHpInternal(1);
            loop.RunUntilCompleted(ChoiceBenchRunner.ReplaceCombatPilesAsync(combat, player,
                [new("STORM_OF_STEEL", 1), new("DEFEND_SILENT"), new("DEFEND_SILENT"), new("DEFEND_SILENT")],
                [], [], []), TimeSpan.FromSeconds(20), "Prepare hand");
            var generator = player.PlayerCombatState!.Hand.Cards[0];
            var context = new BlockingPlayerChoiceContext();
            loop.RunUntilCompleted(PowerCmd.Apply<PillarOfCreationPower>(context, player.Creature,
                1, player.Creature, null, silent: true), TimeSpan.FromSeconds(20), "Apply Pillar");
            loop.RunUntilCompleted(PowerCmd.Apply<JuggernautPower>(context, player.Creature,
                1, player.Creature, null, silent: true), TimeSpan.FromSeconds(20), "Apply Juggernaut");
            var root = HotRootBuilder.BuildFromLive(combat);
            var hot = root.RootState;
            var cold = root.RootCold;
            HotParallelExpander.AssignDeterministicCardUids(ref hot);
            var action = HotAction.PlayCard(0, -1);
            var step = HotCombatEngine.Step(ref hot, ref cold, root.Rules, new HotExecScratch(), action);
            var native = RealCombatDriver.RunRealCombatAction(loop, combat, RealCombatAction.PlayCard(generator));
            var nativeLevels = Generated.Select(card => (int)card.CurrentUpgradeLevel).ToArray();
            var hotLevels = new List<int>();
            for (int i = 0; i < hot.TotalCardCount; i++)
                if (root.Rules.Cards[hot.Cards[i].CardDefId].CustomCardId == HotCustomCardId.Shiv)
                    hotLevels.Add(hot.Cards[i].UpgradeLevel);
            Console.WriteLine($"Native {native}: [{string.Join(",", nativeLevels)}]. C# {hot.TerminalOutcome}: [{string.Join(",", hotLevels)}].");
            return step.Executed && !step.NeedsChoice && native == HotCombatOutcome.Victory &&
                hot.TerminalOutcome == native && nativeLevels.SequenceEqual(new[] { 0, 0, 0 }) &&
                hotLevels.SequenceEqual(nativeLevels) ? 0 : 1;
        }
        finally
        {
            RealCombatDriver.CleanupActiveRun();
        }
    }
}
