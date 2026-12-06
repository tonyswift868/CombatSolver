using CombatSolver;
using CombatSolver.HotKernel;
using CombatSolver.HotSearch;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.TestSupport;

namespace OfflineSearchHarness;

internal static partial class HotRuleParityChecks
{
    private static bool CheckAfterPlaySurvivor(MainLoopContext loop, string rustPath)
    {
        var combat = Start616Fight(loop);
        var player = LocalContext.GetMe(combat)!;
        loop.RunUntilCompleted(ChoiceBenchRunner.ReplaceCombatPilesAsync(combat, player,
            [new("SURVIVOR"), new("FLICK_FLACK"), new("NEUTRALIZE")],
            [new("DEADLY_POISON"), new("BACKFLIP")], [], []), Timeout, "Prepare Survivor/Sly");
        var survivor = player.PlayerCombatState!.Hand.Cards[0];
        var sly = player.PlayerCombatState.Hand.Cards[1];
        if (!sly.IsSlyThisTurn)
            throw new InvalidDataException("The Survivor fixture requires a native Sly card.");
        int hp = combat.Enemies.Single().CurrentHp;
        var root = HotRootBuilder.BuildFromLive(combat);
        var play = HotAction.PlayCard(0, -1);
        var native = RealCombatAction.PlayCard(survivor, null);
        using RustLockstepOracle oracle = new(rustPath);
        oracle.Start(combat, trackAccounting: false);
        oracle.Bind(combat, play, native);
        var prompts = new List<LockstepChoicePrompt>();
        var selector = PrepareAfterPlayChoices(root, play, [Pick616("FLICK_FLACK")], prompts, out var hot, out var cold);
        HotCombatOutcome outcome;
        using (RunManager.Instance.CardSelectorStack.PushSelector(player, selector))
            outcome = RealCombatDriver.RunRealCombatAction(loop, combat, native, externalErrorProbe: () => selector.LastError);
        oracle.CompareAfter(combat, outcome, in hot, prompts, 1);
        AssertManagedBoundary616(combat, in hot, cold, root.Rules);
        var pcs = player.PlayerCombatState!;
        bool equal = prompts is [{ Selection.Count: 1 }] && pcs.Hand.Cards.Single().Id.Entry == "NEUTRALIZE"
            && pcs.DrawPile.Cards.Count == 2 && pcs.DiscardPile.Cards.Contains(sly)
            && combat.Enemies.Single().CurrentHp < hp;
        Console.WriteLine($"[{(equal ? "PASS" : "DIFF")}] Survivor discarded a Sly instance, it played, and no extra card was drawn.");
        return equal;
    }

    private static bool CheckAfterPlayChip(MainLoopContext loop, string[] picks)
    {
        var spec = new CombatSetupSpec
        {
            CharacterId = "SILENT", Seed = "GKDUQN5PSEYK", ClearStarterRelics = true,
            Relics = ["GAMBLING_CHIP", "UNCEASING_TOP"],
        };
        IDisposable? selection = null;
        LockstepCardSelector? selector = null;
        var prompts = new List<LockstepChoicePrompt>();
        CombatHotState hot = default;
        HotColdSidecar? cold = null;
        HotRules? rules = null;
        int hp = 0;
        CombatState combat;
        try
        {
            combat = ChoiceBenchRunner.StartCombatWithOpeningObserver(loop, spec, live =>
            {
                var player = LocalContext.GetMe(live)!;
                loop.RunUntilCompleted(ChoiceBenchRunner.ReplaceCombatPilesAsync(live, player, [],
                    [
                        new("FLICK_FLACK"), new("DEFEND_SILENT"), new("STRIKE_SILENT"),
                        new("BACKFLIP"), new("NEUTRALIZE"), new("DEADLY_POISON"),
                        new("POISONED_STAB"), new("WOUND"),
                    ], [], []), Timeout, "Prepare Gambling Chip");
                var root = HotRootBuilder.BuildFromLive(live);
                rules = root.Rules;
                var action = HotAction.TurnSetup();
                hp = live.Enemies.Single().CurrentHp;
                selector = PrepareAfterPlayChoices(root, action, [.. picks.Select(Pick616), new(HotChoiceKind.None, "", 0, "", -1)],
                    prompts, out hot, out cold);
                selection = RunManager.Instance.CardSelectorStack.PushSelector(player, selector);
            });
        }
        finally { selection?.Dispose(); }

        if (selector?.LastError is { } error)
            throw error;
        var prompt = prompts.Single();
        if (prompt.Max != 999999999 || prompt.Min != 0 || prompt.Options.Count != 5)
            throw new InvalidDataException("Unexpected native Gambling Chip selection bounds or hand.");
        AssertManagedBoundary616(combat, in hot, cold, rules!);
        var pcs = LocalContext.GetMe(combat)!.PlayerCombatState!;
        bool playedSly = combat.Enemies.Single().CurrentHp < hp;
        bool equal = prompts.Count == 1 && prompts[0].Selection.Count == picks.Length
            && pcs.Hand.Cards.Count == 5 && pcs.DrawPile.Cards.Count == 3 - picks.Length
            && pcs.DiscardPile.Cards.Count == picks.Length && playedSly == picks.Contains("FLICK_FLACK");
        Console.WriteLine($"[{(equal ? "PASS" : "DIFF")}] Gambling Chip picks={picks.Length} slyPlayed={playedSly} hand={pcs.Hand.Cards.Count} draw={pcs.DrawPile.Cards.Count} discard={pcs.DiscardPile.Cards.Count}");
        return equal;
    }

    private static bool CheckAfterPlayParadox(MainLoopContext loop)
    {
        var spec = new CombatSetupSpec
        {
            CharacterId = "SILENT", Seed = "GKDUQN5PSEYK", ClearStarterRelics = true,
            Relics = ["CHOICES_PARADOX", "UNCEASING_TOP"],
        };
        IDisposable? selection = null;
        var prompts = new List<LockstepChoicePrompt>();
        HotRootBundle? root = null;
        CombatState combat;
        try
        {
            combat = ChoiceBenchRunner.StartCombatWithOpeningObserver(loop, spec, live =>
            {
                root = HotRootBuilder.BuildFromLive(live);
                selection = RunManager.Instance.CardSelectorStack.PushSelector(LocalContext.GetMe(live)!,
                    new ParadoxRewardSelector(prompts));
            });
        }
        finally { selection?.Dispose(); }

        var prompt = prompts.Single();
        string selectedId = prompt.Options[prompt.Selection.Single()].Id.Entry;
        ReplayAfterPlayChoices(root!, HotAction.TurnSetup(), [new(HotChoiceKind.GeneratedCard, selectedId, 0, "", 0)],
            out var hot, out var cold, out _, out _);
        AssertManagedBoundary616(combat, in hot, cold, root!.Rules);
        var generated = LocalContext.GetMe(combat)!.PlayerCombatState!.Hand.Cards.Single(card => card.DeckVersion is null);
        var managed = hot.Cards[hot.HandCount - 1];
        bool equal = prompts is [{ Selection.Count: 1 }] && generated.Id.Entry == selectedId
            && generated.Keywords.Contains(CardKeyword.Retain) && root.Rules.Cards[managed.CardDefId].Entry == selectedId
            && (managed.Flags & HotCardFlags.HasDeckVersion) == 0 && (managed.LocalKeywordsMask & HotCardKeywordMask.Retain) != 0;
        Console.WriteLine($"[{(equal ? "PASS" : "DIFF")}] Choices Paradox generated {selectedId}; deck={generated.DeckVersion is not null}; retain={generated.Keywords.Contains(CardKeyword.Retain)}");
        return equal;
    }

    private sealed class ParadoxRewardSelector(List<LockstepChoicePrompt> prompts) : ICardSelector
    {
        private CardModel Select(CardModel[] cards, int min, int max)
        {
            prompts.Add(new(cards, min, max, [0]));
            return cards[0];
        }

        public Task<IEnumerable<CardModel>> GetSelectedCards(IEnumerable<CardModel> cards, int minSelect, int maxSelect)
            => Task.FromResult<IEnumerable<CardModel>>([Select(cards.ToArray(), minSelect, maxSelect)]);

        public CardRewardSelection GetSelectedCardReward(
            IReadOnlyList<CardCreationResult> options, IReadOnlyList<CardRewardAlternative> alternatives)
            => new() { card = Select(options.Select(option => option.Card).ToArray(), 1, 1) };
    }

    private static bool CheckAfterPlayRedraw(MainLoopContext loop, string rustPath)
    {
        var combat = Start616Fight(loop);
        var player = LocalContext.GetMe(combat)!;
        loop.RunUntilCompleted(ChoiceBenchRunner.ReplaceCombatPilesAsync(combat, player, [new("DEFEND_SILENT")],
            [], [], []), Timeout, "Prepare immediate redraw");
        var played = player.PlayerCombatState!.Hand.Cards.Single();
        CardCmd.ApplyKeyword(played, CardKeyword.Retain);
        played.SetToFreeThisTurn();
        using Fight fight = new(loop, combat, rustPath);
        fight.Play("DEFEND_SILENT");
        var hot = fight.Hot;
        string nativeKey = HotImportSupport.FormatLiveChoiceCardKey(played);
        bool equal = fight.ManagedActionCompleted && ReferenceEquals(player.PlayerCombatState.Hand.Cards.Single(), played)
            && hot.HandCount == 1 && nativeKey.Contains("|energy=False:1|", StringComparison.Ordinal)
            && nativeKey.Contains("|deck=False|keywords=Retain|", StringComparison.Ordinal)
            && nativeKey == HotContinuationStamp.FormatChoiceCardKey(in hot.Cards[0], null, fight.Rules);
        Console.WriteLine($"[{(equal ? "PASS" : "DIFF")}] Unceasing Top immediately redrew the same instance and cleanup restored the printed cost: {nativeKey}");
        return equal;
    }

    private static bool CheckAfterPlayPending(MainLoopContext loop, bool exhaust)
    {
        var combat = RealCombatDriver.StartCombat(loop, new CombatSetupSpec
        {
            CharacterId = "SILENT", Seed = "GKDUQN5PSEYK", ClearStarterRelics = true,
            Relics = exhaust ? [] : ["UNCEASING_TOP"],
            InitialPowers = exhaust ? [new("STRATAGEM_POWER", 1), new("DARK_EMBRACE_POWER", 1)]
                : [new("STRATAGEM_POWER", 1)],
        });
        var player = LocalContext.GetMe(combat)!;
        loop.RunUntilCompleted(ChoiceBenchRunner.ReplaceCombatPilesAsync(combat, player, [new("DEFEND_SILENT")],
            [], [new("BACKFLIP"), new("NEUTRALIZE")], []), Timeout, "Prepare post-play choice");
        var played = player.PlayerCombatState!.Hand.Cards.Single();
        if (exhaust)
            CardCmd.ApplyKeyword(played, CardKeyword.Exhaust);
        played.SetToFreeThisTurn();

        var root = HotRootBuilder.BuildFromLive(combat);
        var probe = root.RootState;
        HotParallelExpander.AssignDeterministicCardUids(ref probe);
        var uid = probe.Cards[0].CardUid;
        var coldProbe = root.RootCold;
        HotExecScratch scratch = new();
        var action = HotAction.PlayCard(0, -1);
        var pending = HotCombatEngine.Step(ref probe, ref coldProbe, root.Rules, scratch, action);
        var atPrompt = HotCombatEngine.FindCardIndexByUidAnyPile(in probe, uid);
        string pendingKey = atPrompt < 0 ? "" : HotContinuationStamp.FormatChoiceCardKey(in probe.Cards[atPrompt], coldProbe, root.Rules);
        if (!pending.NeedsChoice || scratch.PendingChoiceKind != HotChoiceKind.DrawPile
            || !pendingKey.Contains("|energy=False:0|", StringComparison.Ordinal))
        {
            Console.WriteLine($"[DIFF] Pending Stratagem must see the played card still free: {pending}, {pendingKey}");
            return false;
        }
        Console.WriteLine($"[PASS] Pending Stratagem still has played UID {uid} at cost 0 (exhaust={exhaust}).");

        var native = RealCombatAction.PlayCard(played, null);
        var prompts = new List<LockstepChoicePrompt>();
        var selector = PrepareAfterPlayChoices(root, action,
            [new(HotChoiceKind.DrawPile, "NEUTRALIZE", 0, "", -1)], prompts, out var hot, out var cold);
        using (RunManager.Instance.CardSelectorStack.PushSelector(player, selector))
            RealCombatDriver.RunRealCombatAction(loop, combat, native, externalErrorProbe: () => selector.LastError);
        AssertManagedBoundary616(combat, in hot, cold, root.Rules);
        int after = HotCombatEngine.FindCardIndexByUidAnyPile(in hot, uid);
        string nativeKey = HotImportSupport.FormatLiveChoiceCardKey(played);
        bool restored = prompts is [{ Selection.Count: 1 }] && after >= 0
            && nativeKey.Contains("|energy=False:1|", StringComparison.Ordinal)
            && nativeKey == HotContinuationStamp.FormatChoiceCardKey(in hot.Cards[after], cold, root.Rules);
        Console.WriteLine($"[{(restored ? "PASS" : "DIFF")}] Resolving the Stratagem choice expires the same UID's cost (exhaust={exhaust}).");
        return restored;
    }

    private static CombatState Start616Fight(MainLoopContext loop) => RealCombatDriver.StartCombat(loop, new CombatSetupSpec
    {
        CharacterId = "SILENT", Seed = "GKDUQN5PSEYK", ClearStarterRelics = true,
        Relics = ["UNCEASING_TOP"],
    });

    private static RecordedFuzzChoice Pick616(string id) => new(HotChoiceKind.HandCard, id, 0, "", -1);

    private static LockstepCardSelector PrepareAfterPlayChoices(
        HotRootBundle root, HotAction action, RecordedFuzzChoice[] picks, List<LockstepChoicePrompt> prompts,
        out CombatHotState hot, out HotColdSidecar? cold)
    {
        ReplayAfterPlayChoices(root, action, picks, out hot, out cold, out var resolved, out var autoSkippable);
        return new(resolved, autoSkippable, prompts.Add);
    }

    private static void ReplayAfterPlayChoices(
        HotRootBundle root, HotAction action, RecordedFuzzChoice[] picks, out CombatHotState hot, out HotColdSidecar? cold,
        out RecordedFuzzChoice[] resolved, out bool[] autoSkippable)
    {
        var origin = root.RootState;
        HotParallelExpander.AssignDeterministicCardUids(ref origin);
        CombatDiffFuzzer.ResolveReplayChoices(in origin, root.RootCold, root.Rules, new(), action, picks,
            new HotChoiceSelection[HotLimits.MaxChoicesPerAction], out hot, out cold, out resolved, out autoSkippable, out _);
        if (resolved.Length != picks.Length)
            throw new InvalidDataException($"Expected {picks.Length} choices including confirmation, resolved {resolved.Length}.");
    }

    private static void AssertManagedBoundary616(CombatState combat, in CombatHotState hot, HotColdSidecar? cold, HotRules rules)
    {
        var simulated = new ContinuationStamp(HotContinuationStamp.CaptureFromHot(in hot, cold, rules));
        var native = new ContinuationStamp(HotContinuationStamp.StripModStampSections(ContinuationStamp.CaptureLive(combat).StateText));
        if (simulated.StateText != native.StateText)
            throw new InvalidDataException(native.DescribeFirstDifference(simulated));
    }
}
