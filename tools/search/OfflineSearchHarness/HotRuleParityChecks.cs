using CombatSolver;
using CombatSolver.HotKernel;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Models.Powers;

namespace OfflineSearchHarness;

internal static partial class HotRuleParityChecks
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    public static int Run(string scenario, string rustPath)
    {
        MainLoopContext loop = new();
        GameBootstrap.EnsureBootstrapped(loop);
        try
        {
            return scenario switch
            {
                "illusion" => CheckIllusion(loop, rustPath),
                "after-play-cost" => CheckAfterPlayCost(loop, rustPath),
                "after-play-survivor" => CheckAfterPlaySurvivor(loop, rustPath),
                "after-play-chip-0" => CheckAfterPlayChip(loop, []),
                "after-play-chip-2" => CheckAfterPlayChip(loop, ["DEFEND_SILENT", "BACKFLIP"]),
                "after-play-chip-sly" => CheckAfterPlayChip(loop, ["FLICK_FLACK", "DEFEND_SILENT"]),
                "after-play-paradox" => CheckAfterPlayParadox(loop),
                "after-play-redraw" => CheckAfterPlayRedraw(loop, rustPath),
                "after-play-pending" => CheckAfterPlayPending(loop, exhaust: false),
                "after-play-pending-exhaust" => CheckAfterPlayPending(loop, exhaust: true),
                "ice-cream" => CheckEnergy(loop, rustPath, iceCream: true),
                "no-ice-cream" => CheckEnergy(loop, rustPath, iceCream: false),
                _ when scenario.StartsWith("upgrade-", StringComparison.Ordinal) => CheckUpgrade(loop, rustPath, scenario[8..]),
                _ => throw new ArgumentException($"Unknown rule parity scenario: {scenario}"),
            } ? 0 : 1;
        }
        finally
        {
            RealCombatDriver.CleanupActiveRun();
        }
    }

    private static bool CheckIllusion(MainLoopContext loop, string rustPath)
    {
        var combat = RealCombatDriver.StartCombat(loop, new CombatSetupSpec
        {
            CharacterId = "SILENT", EncounterId = "FOGMOG_NORMAL",
            Seed = "WAIL597", ActIndex = 2, ClearStarterRelics = true,
            InitialPowers = [new("THORNS_POWER", 3)],
        });
        Player player = LocalContext.GetMe(combat)!;
        Creature primary = combat.Enemies.Single();
        var spawn = CreatureCmd.Add(ModelDb.Monster<Parafright>().ToMutable(), combat, CombatSide.Enemy, null);
        loop.RunUntilCompleted(spawn, Timeout, "Add native Parafright");
        Creature illusion = combat.Enemies.Single(e => e.ModelId.Entry == "PARAFRIGHT");
        illusion.SetCurrentHpInternal(1);
        primary.SetCurrentHpInternal(20);
        loop.RunUntilCompleted(ChoiceBenchRunner.ReplaceCombatPilesAsync(combat, player,
            [new("PIERCING_WAIL")],
            [new("BLUDGEON")], [], []), Timeout, "Prepare Wail");

        using Fight fight = new(loop, combat, rustPath);
        fight.Play("PIERCING_WAIL");
        bool applied = CheckWail(fight, illusion, (1, true, 6, -6))
            & CheckWail(fight, primary, (20, true, 6, -6));
        fight.EndTurn();
        bool retired = CheckWail(fight, illusion, (0, true, 0, -6))
            & CheckWail(fight, primary, (primary.CurrentHp, true, 0, 0))
            & primary.CurrentHp > 0;
        fight.Play("BLUDGEON", primary);
        return applied & retired & fight.Won();
    }

    private static bool CheckWail(Fight fight, Creature enemy, (int, bool, int, int) expected)
    {
        CombatHotState hot = fight.Hot;
        int slot = fight.Slot(enemy);
        var native = (enemy.CurrentHp, fight.Combat.Enemies.Contains(enemy),
            enemy.GetPowerAmount<PiercingWailPower>(), enemy.GetPowerAmount<StrengthPower>());
        var managed = ((int)hot.Enemies[slot].Vital.CurrentHp,
            (hot.Enemies[slot].Vital.Flags & HotCreatureFlags.ActiveInRoster) != 0,
            HotCombatEngine.GetPowerAmountById(in hot, fight.Rules, (byte)(slot + 3), HotPowerId.PiercingWailPower),
            HotCombatEngine.GetPowerAmountById(in hot, fight.Rules, (byte)(slot + 3), HotPowerId.StrengthPower));
        var state = fight.Rust.LastState;
        var creature = state.Creatures.Single(c => c.CombatId == enemy.CombatId);
        var rust = (creature.CurrentHp, state.EnemyHandles.Contains(creature.Handle),
            creature.Powers.SingleOrDefault(p => p.PowerId == "POWER.PIERCING_WAIL_POWER")?.Amount ?? 0,
            creature.Powers.SingleOrDefault(p => p.PowerId == "POWER.STRENGTH_POWER")?.Amount ?? 0);
        return Match($"{enemy.ModelId.Entry} (hp, roster, wail, strength)", expected, native, rust, managed);
    }

    private static bool CheckEnergy(MainLoopContext loop, string rustPath, bool iceCream)
    {
        var spec = new CombatSetupSpec
        {
            Seed = "ENERGY597", ClearStarterDeck = true, ClearStarterRelics = true,
            Relics = iceCream ? ["ICE_CREAM"] : [],
            Cards = [new("OUTMANEUVER"), new("BLUDGEON")],
        };
        Fight? fight = null;
        try
        {
            var combat = ChoiceBenchRunner.StartCombatWithOpeningObserver(loop, spec, preSetup =>
            {
                var pcs = LocalContext.GetMe(preSetup)!.PlayerCombatState!;
                pcs.GainEnergy(2);
                preSetup.Enemies.Single().SetCurrentHpInternal(20);
                fight = new(loop, preSetup, rustPath);
                if (!Match("T1 before setup", 2, pcs.Energy, fight.Rust.LastState.Player.Energy, fight.Hot.Energy))
                    throw new InvalidDataException("Energy fixture did not capture the same pre-reset root.");
            });
            if (fight is null)
                throw new InvalidDataException("First turn setup was not observed.");

            bool Energy(string label, int expected) => Match(label, expected, fight.Player.PlayerCombatState!.Energy,
                fight.Rust.LastState.Player.Energy, fight.Hot.Energy);

            fight.Step(HotAction.TurnSetup(), default);
            bool first = Energy("T1 after reset", 3);
            fight.Play("OUTMANEUVER");
            bool beforeEnd = Energy("T1 unspent energy", 2);
            fight.EndTurn();
            bool later = Energy("T2 base + Outmaneuver + any carryover", iceCream ? 7 : 5);
            fight.Play("BLUDGEON", combat.Enemies.Single());
            return first & beforeEnd & later & fight.Won();
        }
        finally
        {
            fight?.Dispose();
        }
    }

    private static bool Match<T>(string label, T expected, T native, T rust, T managed)
    {
        bool equal = EqualityComparer<T>.Default.Equals(expected, native)
            && EqualityComparer<T>.Default.Equals(native, rust)
            && EqualityComparer<T>.Default.Equals(native, managed);
        Console.WriteLine($"[{(equal ? "PASS" : "DIFF")}] {label}: expected={expected}; native={native}; Rust={rust}; C#={managed}");
        return equal;
    }

    private sealed class Fight : IDisposable
    {
        private readonly MainLoopContext _loop;
        private readonly HotExecScratch _scratch = new();
        private HotColdSidecar? _cold;
        private int _step;
        private HotCombatOutcome _outcome;
        private bool _clean = true;

        public CombatState Combat { get; }
        public Player Player => LocalContext.GetMe(Combat)!;
        public HotRules Rules { get; }
        public RustLockstepOracle Rust { get; }
        public CombatHotState Hot;
        public List<LockstepChoicePrompt> NativePrompts { get; } = [];
        public int ManagedPrompts { get; private set; }
        public bool ManagedActionCompleted => _clean;

        public Fight(MainLoopContext loop, CombatState combat, string rustPath)
        {
            _loop = loop;
            Combat = combat;
            var root = HotRootBuilder.BuildFromLive(combat);
            Hot = root.RootState;
            _cold = root.RootCold;
            Rules = root.Rules;
            Rust = new(rustPath);
            Rust.Start(combat, trackAccounting: false);
        }

        public int Slot(Creature target)
        {
            for (int i = 0; i < Hot.EnemyCount; i++)
                if (Hot.Enemies[i].Vital.CombatId == target.CombatId)
                    return i;
            throw new InvalidDataException($"Enemy {target.ModelId.Entry} missing from C#.");
        }

        public void Play(string id, Creature? target = null, bool compareUpgrade = false)
        {
            var hand = Player.PlayerCombatState!.Hand.Cards;
            int idx = hand.ToList().FindIndex(c => c.Id.Entry == id);
            if (idx < 0)
                throw new InvalidDataException($"Native hand does not contain {id}.");
            Step(HotAction.PlayCard(idx, target is null ? -1 : Slot(target)), RealCombatAction.PlayCard(hand[idx], target), compareUpgrade);
        }

        public void EndTurn() => Step(HotAction.EndTurn(), RealCombatAction.EndTurn());

        public void Step(HotAction action, RealCombatAction native, bool compareUpgrade = false)
        {
            Rust.Bind(Combat, action, native);
            var before = Hot;
            var beforeCold = _cold;
            HotStepResult result = HotCombatEngine.Step(ref Hot, ref _cold, Rules, _scratch, action);
            if (compareUpgrade && result.NeedsChoice)
            {
                ManagedPrompts++;
                Span<HotChoiceSelection> choices = stackalloc HotChoiceSelection[HotLimits.MaxChoicesPerAction];
                int count = HotCombatEngine.EnumerateChoiceOptions(in Hot, _cold, Rules, _scratch, choices);
                var first = choices[..count].ToArray().Single(c => Rules.Cards[c.CardDefId].Entry == "STRIKE_IRONCLAD");
                Hot = before;
                _cold = beforeCold;
                result = HotCombatEngine.Step(ref Hot, ref _cold, Rules, _scratch, action, [first]);
            }
            _outcome = action.Kind == HotActionKind.TurnSetup
                ? RealCombatDriver.GetLiveOutcome(Combat)
                : RealCombatDriver.RunRealCombatAction(_loop, Combat, native);
            Console.WriteLine($"[NATIVE] step={++_step} action={native.Card?.Id.Entry ?? action.Kind.ToString()} round={Combat.RoundNumber} outcome={_outcome} hp={Player.Creature.CurrentHp}");
            try
            {
                Rust.CompareAfter(Combat, _outcome, in Hot, [], _step, compareManaged: false);
            }
            catch (InvalidDataException e) when (compareUpgrade)
            {
                Console.WriteLine($"[RUST CONTROL] {e.Message}");
            }
            if (!result.Executed || result.NeedsChoice || Hot.TerminalOutcome != _outcome)
            {
                _clean = false;
                Console.WriteLine($"[DIFF] C# action: executed={result.Executed}, choice={result.NeedsChoice}, outcome={Hot.TerminalOutcome}");
            }
        }

        public bool Won()
        {
            bool equal = Match("terminal victory HP", Player.Creature.CurrentHp, Player.Creature.CurrentHp,
                Rust.LastState.Player.CurrentHp, Hot.Player.CurrentHp);
            return equal && _clean && _outcome == HotCombatOutcome.Victory;
        }

        public void Dispose() => Rust.Dispose();
    }
}
