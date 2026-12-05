using System.Globalization;
using CombatSolver;
using CombatSolver.HotKernel;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Random;

namespace OfflineSearchHarness;

internal static partial class HotRuleParityChecks
{
    private static bool CheckUpgrade(MainLoopContext loop, string rustPath, string id)
    {
        string character = id switch
        {
            "HIDDEN_DAGGERS" or "STORM_OF_STEEL" or "KNIFE_TRAP" => "SILENT",
            "COMPACT" or "DARKNESS" or "TESLA_COIL" => "DEFECT",
            "MANIFEST_AUTHORITY" => "REGENT",
            "REAVE" => "NECROBINDER",
            _ => "IRONCLAD",
        };
        bool blockKill = id is "ARMAMENTS" or "TRUE_GRIT" or "COMPACT" or "MANIFEST_AUTHORITY";
        bool transformKill = id == "PRIMAL_FORCE";
        var combat = RealCombatDriver.StartCombat(loop, new CombatSetupSpec
        {
            CharacterId = character, EncounterId = "KNIGHTS_ELITE",
            Seed = "UPGRADE597", ActIndex = 2, PlayerHp = 80, PlayerMaxHp = 80, ClearStarterRelics = true,
            Relics = id == "STOKE" ? ["CHARONS_ASHES"] : [],
            InitialOrbs = id == "DARKNESS" ? ["LIGHTNING_ORB", "FROST_ORB", "FROST_ORB"]
                : id == "TESLA_COIL" ? ["LIGHTNING_ORB"] : [],
        });
        var player = LocalContext.GetMe(combat)!;
        var magi = combat.Enemies.Single(enemy => enemy.ModelId.Entry == "MAGI_KNIGHT");
        var enemies = combat.Enemies.ToArray();
        foreach (var enemy in enemies)
            enemy.SetCurrentHpInternal(15);
        magi.SetCurrentHpInternal(id switch
        {
            "TESLA_COIL" => 5, "KNIFE_TRAP" => 3,
            "HIDDEN_DAGGERS" or "STORM_OF_STEEL" => 12, _ => 1,
        });

        ChoiceBenchRunner.CardSpec[] hand = id switch
        {
            "ARMAMENTS" or "TRUE_GRIT" or "PRIMAL_FORCE" or "STOKE" =>
                [new(id, 1), new("STRIKE_IRONCLAD"), new("POMMEL_STRIKE")],
            "HIDDEN_DAGGERS" or "STORM_OF_STEEL" => [new(id, 1), new("FLICK_FLACK"), new("FLICK_FLACK")],
            "COMPACT" => [new(id, 1), new("WOUND"), new("WOUND")],
            _ => [new(id, 1)],
        };
        loop.RunUntilCompleted(ChoiceBenchRunner.ReplaceCombatPilesAsync(combat, player, hand,
            [new("HYPERBEAM"), new("HYPERBEAM")], [],
            id == "KNIFE_TRAP" ? [new("SHIV"), new("SHIV")] : []), Timeout, "Prepare upgrade read");
        var played = player.PlayerCombatState!.Hand.Cards[0];
        BlockingPlayerChoiceContext context = new();
        var dampen = PowerCmd.Apply<DampenPower>(context, player.Creature, 1, magi, null, silent: true);
        loop.RunUntilCompleted(dampen, Timeout, "Apply Dampen");
        dampen.Result!.AddCaster(magi);
        if (played.IsUpgraded)
            throw new InvalidDataException($"{id} was not dampened.");

        if (transformKill)
            loop.RunUntilCompleted(PowerCmd.Apply<PillarOfCreationPower>(context, player.Creature, 1,
                player.Creature, null, silent: true), Timeout, "Apply Pillar of Creation");
        if (blockKill || transformKill)
            loop.RunUntilCompleted(PowerCmd.Apply<JuggernautPower>(context, player.Creature, 3,
                player.Creature, null, silent: true), Timeout, "Apply Juggernaut");
        if (blockKill || transformKill || id == "DARKNESS")
        {
            // Keep the real RNG draw in the tested action; choose a starting point that hits the caster.
            Rng rng = combat.RunState.Rng.CombatTargets;
            while (new Rng(rng.ToSerializable()).NextItem(combat.Enemies) != magi)
                rng.NextItem(combat.Enemies);
        }

        using Fight fight = new(loop, combat, rustPath);
        var choice = new LockstepCardSelector(
            id is "ARMAMENTS" or "TRUE_GRIT" ?
                [new(HotChoiceKind.HandCard, "STRIKE_IRONCLAD", 0, "", -1)] : [],
            observeChoice: fight.NativePrompts.Add);
        using (CardSelectorStack.SetTestSelector(choice))
            fight.Play(id, id is "KNIFE_TRAP" or "TESLA_COIL" or "JACKPOT" or "REAVE" ? magi : null,
                compareUpgrade: true);

        if (!magi.IsDead || !played.IsUpgraded)
            throw new InvalidDataException($"{id}: native did not kill the Dampen caster and restore the played card.");

        var native = InCombatLiveStateCapturer.Capture(combat, new BattleDamageSnapshot(0, 0, 0, [])).LiveState;
        var rust = fight.Rust.LastState;
        string Measure(RustKernelLiveStateDto state)
        {
            string Pile(IReadOnlyList<int> handles) => string.Join(",", handles.Select(h =>
            {
                var card = state.Cards.Single(c => c.Handle == h);
                return $"{card.CardId.Split('.')[^1]}+{card.UpgradeLevel}";
            }));
            return id switch
            {
                "DARKNESS" => state.Player.Orbs.Single(o => o.OrbId.EndsWith(".DARK_ORB", StringComparison.Ordinal))
                    .RawEvokeValue?.ToString("G29", CultureInfo.InvariantCulture) ?? "<missing>",
                "TESLA_COIL" => EnemyHp(enemies.Select(e => e == magi && state == native ? e.CurrentHp :
                    state.Creatures.Single(c => c.CombatId == e.CombatId).CurrentHp)),
                "KNIFE_TRAP" or "TRUE_GRIT" => Pile(state.Player.ExhaustHandles),
                "REAVE" => Pile(state.Player.DrawHandles),
                _ => Pile(state.Player.HandHandles),
            };
        }
        CombatHotState hot = fight.Hot;
        string HotPile(int start, int count) => string.Join(",", Enumerable.Range(start, count).Select(i =>
        {
            var card = hot.Cards[i];
            return $"{fight.Rules.Cards[card.CardDefId].Entry}+{card.UpgradeLevel}";
        }));
        string managed = id switch
        {
            "DARKNESS" => Enumerable.Range(0, hot.OrbCount).Select(i => hot.Orbs[i]).Last().EvokeVal.ToString(),
            "TESLA_COIL" => EnemyHp(enemies.Select(e => (int)hot.Enemies[fight.Slot(e)].Vital.CurrentHp)),
            "KNIFE_TRAP" or "TRUE_GRIT" => HotPile(hot.ExhaustStart, hot.ExhaustCount),
            "REAVE" => HotPile(hot.DrawStart, hot.DrawCount),
            _ => HotPile(0, hot.HandCount),
        };
        string nativeValue = Measure(native);
        string rustValue = Measure(rust);
        bool sameEnemyHp = enemies.All(e => hot.Enemies[fight.Slot(e)].Vital.CurrentHp == e.CurrentHp);
        bool passed = managed == nativeValue && fight.ManagedPrompts == fight.NativePrompts.Count
            && fight.ManagedActionCompleted && sameEnemyHp;
        Console.WriteLine($"[{(passed ? "PASS" : "DIFF")}] {id}: native={nativeValue}; Rust={rustValue}; C#={managed}; " +
            $"choice native/C#={fight.NativePrompts.Count}/{fight.ManagedPrompts}; same enemy HP={sameEnemyHp}");

        HotCombatOutcome outcome = HotCombatOutcome.Ongoing;
        for (int i = 0; i < 2 && outcome == HotCombatOutcome.Ongoing; i++)
        {
            outcome = RealCombatDriver.RunRealCombatAction(loop, combat, RealCombatAction.EndTurn());
            if (outcome == HotCombatOutcome.Ongoing)
            {
                var finisher = player.PlayerCombatState.Hand.Cards.First(c => c.Id.Entry == "HYPERBEAM");
                outcome = RealCombatDriver.RunRealCombatAction(loop, combat, RealCombatAction.PlayCard(finisher));
            }
        }
        Console.WriteLine($"[NATIVE TERMINAL] {id} round={combat.RoundNumber} outcome={outcome} hp={player.Creature.CurrentHp}");
        return passed && outcome == HotCombatOutcome.Victory;
    }

    private static string EnemyHp(IEnumerable<int> values) => string.Join(",", values);
}
