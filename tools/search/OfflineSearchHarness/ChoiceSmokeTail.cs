using System.Reflection;
using CombatSolver;
using CombatSolver.HotKernel;
using CombatSolver.HotSearch;
using MegaCrit.Sts2.Core.Entities.Cards;

namespace OfflineSearchHarness;

internal static class ChoiceSmokeTail
{
    private delegate List<PlanCardChoice> BuildPlanChoices(
        in CombatHotState before, HotColdSidecar? cold, HotRules rules,
        SolverDisplayNames names, HotAction action, ReadOnlySpan<HotChoiceSelection> choices,
        PlanChoiceTiming? timingOverride);

    internal static void Assert(in CombatHotState before, HotColdSidecar? cold, HotRules rules,
        SolverDisplayNames names, HotAction action, HotChoiceSelection picked,
        IReadOnlyList<LockstepChoicePrompt> nativePrompts, int nativeConsumed)
    {
        if (nativePrompts is not [var prompt] || nativeConsumed != 1 || prompt.Min != 1
            || prompt.Max != 1 || prompt.Options.Count < 2 || prompt.Selection is not [0])
        {
            throw new InvalidDataException("choice-smoke must execute one non-implicit native prompt and consume option 0.");
        }
        var nativeCard = prompt.Options[0];
        var materialize = typeof(HotPlanMaterializer)
            .GetMethod("MaterializeChoicesForAction", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<BuildPlanChoices>();
        PlanCardChoice expected = materialize(in before, cold, rules, names, action, [picked], null).Single();
        PlanCardToken expectedCard = expected.Cards.Single();
        if (expected.SourceId != "TRUE_GRIT" || expected.Effect != PlanChoiceEffect.Exhaust
            || expected.SourcePile != PileType.Hand || expected.Timing != PlanChoiceTiming.Action
            || expectedCard.CardId != nativeCard.Id.Entry || expectedCard.UpgradeLevel != nativeCard.CurrentUpgradeLevel
            || expectedCard.OptionOccurrence != 0)
        {
            throw new InvalidDataException("choice-smoke's materialized prompt does not identify the native Exhaust choice.");
        }

        // Attach the previous transaction's optional terminator after native execution so the
        // usual replay choice resolver cannot consume or silently discard the test input.
        List<PlanCardChoice> actual = materialize(in before, cold, rules, names, action,
            [picked, default(HotChoiceSelection)], null);
        Console.WriteLine($"[CHOICE-TAIL] native={nativePrompts.Count} clean=1 padded={actual.Count}");
        if (actual is not [var only] || only != (expected with { Cards = only.Cards })
            || !only.Cards.SequenceEqual(expected.Cards))
        {
            throw new InvalidDataException("TRUE_GRIT fabricated a second choice after finishing its native selection.");
        }
    }
}
