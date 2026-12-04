using CombatSolver;
using CombatSolver.HotKernel;
using CombatSolver.HotSearch;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;

namespace OfflineSearchHarness;

internal static class ShivReadPoint
{
    public static int Run(string[] args)
    {
        string cardId = args[0];
        bool generation = args[1] == "generation";
        var loop = new MainLoopContext();
        GameBootstrap.EnsureBootstrapped(loop);
        try
        {
            var combat = RealCombatDriver.StartCombat(loop, new CombatSetupSpec
            {
                CharacterId = "SILENT", EncounterId = "KNIGHTS_ELITE",
                Seed = "SHIVREADPOINT587", ActIndex = 2, ClearStarterRelics = true
            });
            var player = LocalContext.GetMe(combat)!;
            var magi = combat.Enemies.Single(enemy => enemy.ModelId.Entry == "MAGI_KNIGHT");
            magi.SetCurrentHpInternal(generation ? 1 : 12);
            string discard = generation ? "DEFEND_SILENT" : "FLICK_FLACK";
            loop.RunUntilCompleted(ChoiceBenchRunner.ReplaceCombatPilesAsync(combat, player,
                [new(cardId, 1), new(discard), new(discard)], [], [], []),
                TimeSpan.FromSeconds(20), "Prepare hand");
            CardModel generator = player.PlayerCombatState!.Hand.Cards[0];
            var context = new BlockingPlayerChoiceContext();
            var dampen = PowerCmd.Apply<DampenPower>(context, player.Creature, 1, magi, null, silent: true);
            loop.RunUntilCompleted(dampen, TimeSpan.FromSeconds(20), "Apply Dampen");
            dampen.Result!.AddCaster(magi);
            if (generation)
            {
                loop.RunUntilCompleted(PowerCmd.Apply<PillarOfCreationPower>(context, player.Creature,
                    1, player.Creature, null, silent: true), TimeSpan.FromSeconds(20), "Apply Pillar");
                loop.RunUntilCompleted(PowerCmd.Apply<JuggernautPower>(context, player.Creature,
                    1, player.Creature, null, silent: true), TimeSpan.FromSeconds(20), "Apply Juggernaut");
            }
            if (generator.CurrentUpgradeLevel != 0)
                throw new InvalidDataException("Dampen did not downgrade the generator.");
            var root = HotRootBuilder.BuildFromLive(combat);
            var hot = root.RootState;
            var cold = root.RootCold;
            var rules = root.Rules;
            HotParallelExpander.AssignDeterministicCardUids(ref hot);
            string nativeBefore = HotContinuationStamp.StripModStampSections(ContinuationStamp.CaptureLive(combat).StateText);
            string hotBefore = HotContinuationStamp.CaptureFromHot(in hot, cold, rules);
            if (nativeBefore != hotBefore)
                throw new InvalidDataException(new ContinuationStamp(nativeBefore).DescribeFirstDifference(new ContinuationStamp(hotBefore)));
            var nativeAction = RealCombatAction.PlayCard(generator);
            var hotAction = HotAction.PlayCard(0, -1);
            using var rust = args.Length > 2 ? new RustLockstepOracle(args[2]) : null;
            rust?.Start(combat, trackAccounting: false);
            rust?.Bind(combat, hotAction, nativeAction);

            var step = HotCombatEngine.Step(ref hot, ref cold, rules, new HotExecScratch(), hotAction);
            var outcome = RealCombatDriver.RunRealCombatAction(loop, combat, nativeAction);
            var nativeAfter = HotContinuationStamp.StripModStampSections(ContinuationStamp.CaptureLive(combat).StateText);
            var hotAfter = HotContinuationStamp.CaptureFromHot(in hot, cold, rules);
            string nativeHand = string.Join(",", player.PlayerCombatState.Hand.Cards.Select(c => $"{c.Id.Entry}+{c.CurrentUpgradeLevel}"));
            string hotHand = string.Join(",", Enumerable.Range(0, hot.HandCount).Select(i => $"{rules.Cards[hot.Cards[i].CardDefId].CustomCardId}+{hot.Cards[i].UpgradeLevel}"));
            Console.WriteLine($"{cardId}/{args[1]} outcome={outcome} Magi.hp={magi.CurrentHp} generator={generator.CurrentUpgradeLevel} native.hand={nativeHand} csharp.hand={hotHand} csharp.equal={nativeAfter == hotAfter} executed={step.Executed} needsChoice={step.NeedsChoice}");
            if (nativeAfter != hotAfter)
                Console.WriteLine(new ContinuationStamp(nativeAfter).DescribeFirstDifference(new ContinuationStamp(hotAfter)));
            bool rustEqual = true;
            try
            {
                rust?.CompareAfter(combat, outcome, in hot, [], 1);
            }
            catch (InvalidDataException e)
            {
                Console.WriteLine(e.Message);
                rustEqual = false;
            }
            bool passed = magi.IsDead && generator.IsUpgraded && nativeHand == "SHIV+1,SHIV+1"
                && nativeAfter == hotAfter && rustEqual && step.Executed && !step.NeedsChoice;
            return passed ? 0 : 1;
        }
        finally
        {
            RealCombatDriver.CleanupActiveRun();
        }
    }
}
