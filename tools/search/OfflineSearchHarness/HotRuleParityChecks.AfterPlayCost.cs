using CombatSolver;
using CombatSolver.HotKernel;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;

namespace OfflineSearchHarness;

internal static partial class HotRuleParityChecks
{
    private static bool CheckAfterPlayCost(MainLoopContext loop, string rustPath)
    {
        // 616, plan[24]: preserve the actual ordered discard, shuffle seed,
        // and instance distinction that was lost at the following Tools prompt.
        var combat = RealCombatDriver.StartCombat(loop, new CombatSetupSpec
        {
            CharacterId = "SILENT", Seed = "GKDUQN5PSEYK", ClearStarterRelics = true,
            Relics = ["UNCEASING_TOP"],
            Cards = [new("ESCAPE_PLAN")],
        });
        var player = LocalContext.GetMe(combat)!;
        loop.RunUntilCompleted(ChoiceBenchRunner.ReplaceCombatPilesAsync(combat, player,
            [new("DEFEND_SILENT")], [],
            [
                new("BACKFLIP"), new("BACKFLIP", 1), new("ESCAPE_PLAN"), new("POISONED_STAB"),
                new("NEUTRALIZE"), new("DEADLY_POISON"), new("BACKFLIP"), new("DEFEND_SILENT"),
                new("HAZE", 1), new("DEFEND_SILENT", 1), new("DEFEND_SILENT"), new("STRIKE_SILENT"),
                new("SURVIVOR", 1), new("STRIKE_SILENT", 1), new("STRIKE_SILENT"), new("STRIKE_SILENT"),
                new("ESCAPE_PLAN"), new("DEFEND_SILENT"), new("DEADLY_POISON"),
            ], []), Timeout, "Prepare 616 reshuffle");
        var pcs = player.PlayerCombatState!;
        pcs.DiscardPile.Cards[2].DeckVersion = player.Deck.Cards.Single(card => card.Id.Entry == "ESCAPE_PLAN");
        CardCmd.ApplyKeyword(pcs.DiscardPile.Cards[16], CardKeyword.Retain);
        CardModel played = pcs.Hand.Cards.Single();
        played.SetToFreeThisTurn();
        string playedKey = HotImportSupport.FormatLiveChoiceCardKey(played);
        if (!playedKey.Contains("|energy=False:0|", StringComparison.Ordinal))
            throw new InvalidDataException("616 fixture did not make the last Defend free.");

        using Fight fight = new(loop, combat, rustPath);
        fight.Play("DEFEND_SILENT");
        var resultKey = HotImportSupport.FormatLiveChoiceCardKey(played);
        if (!resultKey.Contains("|energy=False:1|", StringComparison.Ordinal))
            throw new InvalidDataException($"Native failed to clean up after playing: {resultKey}");

        // Take the first card from Hand because Unceasing Top draws immediately
        // after the shuffle. Retain distinguishes the two same-name Escape Plans.
        string[] native = pcs.Hand.Cards.Concat(pcs.DrawPile.Cards).Select(c =>
            $"{c.Id.Entry}+{c.CurrentUpgradeLevel}{(c.Keywords.Contains(CardKeyword.Retain) ? "~" : "")}").ToArray();
        var hot = fight.Hot;
        string[] managed = Enumerable.Range(0, hot.HandCount + hot.DrawCount).Select(i =>
        {
            var c = hot.Cards[i];
            return $"{fight.Rules.Cards[c.CardDefId].Entry}+{c.UpgradeLevel}" +
                ((c.LocalKeywordsMask & HotCardKeywordMask.Retain) != 0 ? "~" : "");
        }).ToArray();
        Console.WriteLine($"[616] native={string.Join(",", native)}");
        Console.WriteLine($"[616] managed={string.Join(",", managed)}");
        var managedResult = Enumerable.Range(0, hot.HandCount + hot.DrawCount).Select(i =>
            HotContinuationStamp.FormatChoiceCardKey(in hot.Cards[i], null, fight.Rules)).ToArray();
        var nativeResult = pcs.Hand.Cards.Concat(pcs.DrawPile.Cards)
            .Select(c => HotImportSupport.FormatLiveChoiceCardKey(c)).ToArray();
        bool equal = fight.ManagedActionCompleted && native.Length == 20
            && native.SequenceEqual(managed) && nativeResult.SequenceEqual(managedResult);
        Console.WriteLine($"[{(equal ? "PASS" : "DIFF")}] 616: Unceasing Top orders the 20 instances before expiring cost.");
        return equal;
    }
}
