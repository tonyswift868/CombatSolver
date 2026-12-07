using System.Security.Cryptography;
using CombatSolver.HotKernel;
using CombatSolver.HotSearch;

// Ongoing-score checks for enemies whose own death adds enemies (Infested, Stock, Surprise):
//  1. killing such an enemy must not drop the score by the HP of what it spawns;
//  2. states without such enemies must score exactly as the baseline DLL does
//     (run the baseline once, then pass its fingerprint with --expect-ordinary).
// Usage: OfflineSearchHarness [--expect-ordinary <sha256>]

string? expectOrdinary = args.Length == 2 && args[0] == "--expect-ordinary" ? args[1].ToUpperInvariant() : null;
int failures = 0;

// Real 829 T7 spawn: the Phrog at 1 HP died into Wrigglers of 20, 21, 22 and 18 HP (range 18..22, midpoint 20).
// The only score the kill may lose is that roll's excess over the midpoint: 81 - 4 * 20 = 1 HP.
failures += CheckKill("Infested 829 T7", Rules(wriggler: (18, 22)),
    before: [(1, [(HotPowerId.InfestedPower, 4)])],
    after: [(20, []), (21, []), (22, []), (18, [])],
    allowedLossHp: 1);
// A different range proves the estimate follows the spawn's rules data, not a fixed number.
failures += CheckKill("Infested other range", Rules(wriggler: (30, 40)),
    before: [(1, [(HotPowerId.InfestedPower, 4)])],
    after: [(31, []), (33, []), (37, []), (39, [])],
    allowedLossHp: 0);
// Axebot Stock 2 -> Axebot (70 + 10) with Stock 1 -> Axebot (70 + 20) without Stock.
failures += CheckKill("Stock chain", Rules(),
    before: [(5, [(HotPowerId.StockPower, 2)])],
    after: [(80, [(HotPowerId.StockPower, 1)])],
    allowedLossHp: 0);
// Gremlin Merc death adds a Fat (13..17) and a Sneaky (10..14) Gremlin.
failures += CheckKill("Surprise", Rules(fat: (13, 17), sneaky: (10, 14)),
    before: [(3, [(HotPowerId.SurprisePower, 1)])],
    after: [(15, []), (12, [])],
    allowedLossHp: 0);

string ordinary = OrdinaryFingerprint();
Console.WriteLine($"ORDINARY_SCORE_SHA256={ordinary}");
if (expectOrdinary != null && ordinary != expectOrdinary)
{
    Console.WriteLine($"FAIL ordinary states: fingerprint differs from baseline {expectOrdinary}");
    failures++;
}

Console.WriteLine(failures == 0 ? "DEATH_SPAWN_WORKLOAD_OK" : $"DEATH_SPAWN_WORKLOAD_FAILED failures={failures}");
return failures == 0 ? 0 : 1;

static int CheckKill(
    string name,
    HotRules rules,
    (int Hp, (HotPowerId Id, int Amount)[] Powers)[] before,
    (int Hp, (HotPowerId Id, int Amount)[] Powers)[] after,
    int allowedLossHp)
{
    int failures = 0;
    foreach (HotEvalMode mode in Enum.GetValues<HotEvalMode>())
    {
        long scoreBefore = Score(rules, State(rules, before), mode);
        long scoreAfter = Score(rules, State(rules, after), mode);
        long loss = scoreBefore - scoreAfter;
        // 13,500 is the largest per-HP enemy weight among the modes (Offense).
        bool ok = loss <= allowedLossHp * 13_500L;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name} {mode}: before={scoreBefore} after={scoreAfter} loss={loss} allowed={allowedLossHp * 13_500L}");
        if (!ok)
            failures++;
    }
    return failures;
}

static string OrdinaryFingerprint()
{
    // Every enemy power here either has no AfterDeath hook or one that adds no new enemy.
    HotPowerId[] ordinaryPowers =
    [
        HotPowerId.StrengthPower, HotPowerId.ExplosivePower, HotPowerId.WeakPower, HotPowerId.VulnerablePower,
        HotPowerId.PoisonPower, HotPowerId.DoomPower, HotPowerId.MinionPower, HotPowerId.CrabRagePower,
        HotPowerId.RitualPower, HotPowerId.ArtifactPower, HotPowerId.ReattachPower, HotPowerId.AdaptablePower,
        HotPowerId.IllusionPower,
    ];
    HotRules rules = Rules();
    Random random = new(830);
    using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    Span<byte> buffer = stackalloc byte[8];
    for (int n = 0; n < 4000; n++)
    {
        var enemies = new (int, (HotPowerId, int)[])[random.Next(1, 6)];
        for (int e = 0; e < enemies.Length; e++)
        {
            var powers = new (HotPowerId, int)[random.Next(0, 4)];
            for (int p = 0; p < powers.Length; p++)
                powers[p] = (ordinaryPowers[random.Next(ordinaryPowers.Length)], random.Next(1, 12));
            enemies[e] = (random.Next(1, 121), powers);
        }
        CombatHotState state = State(rules, enemies, playerHp: random.Next(1, 71), energy: random.Next(0, 4),
            block: random.Next(0, 31));
        foreach (HotEvalMode mode in Enum.GetValues<HotEvalMode>())
        {
            BitConverter.TryWriteBytes(buffer, Score(rules, state, mode));
            hash.AppendData(buffer);
        }
    }
    return Convert.ToHexString(hash.GetHashAndReset());
}

static long Score(HotRules rules, CombatHotState state, HotEvalMode mode)
{
    HotSearchPolicy policy = default;
    HotEvalLookup lookup = new(rules);
    HotFastSummary summary = HotEvaluator.ExtractStage1(in state, in policy);
    if (summary.Outcome != HotCombatOutcome.Ongoing || summary.IsDefeat || summary.IsVictory)
        throw new InvalidOperationException("Check states must be ongoing.");
    HotEvaluator.EvaluateState(in state, null, rules, in policy, in lookup, in summary, 0, 1, mode, out HotEvalFeatures eval);
    return eval.Score;
}

static CombatHotState State(
    HotRules rules,
    (int Hp, (HotPowerId Id, int Amount)[] Powers)[] enemies,
    int playerHp = 61,
    int energy = 2,
    int block = 0)
{
    CombatHotState state = new()
    {
        Player = new() { CurrentHp = playerHp, MaxHp = 70, Block = block, Flags = HotCreatureFlags.Alive },
        CombatFlags = HotCombatFlags.IsInProgress,
        Energy = energy,
        PlayerTurnNumber = 7,
        EnemyCount = (byte)enemies.Length,
        RosterCount = (byte)enemies.Length,
        MaxHandSize = 10,
    };
    int powerCount = 0;
    for (int i = 0; i < enemies.Length; i++)
    {
        state.ActiveEnemyRoster[i] = (byte)i;
        state.Enemies[i] = new()
        {
            CurrentMoveNode = -1,
            Vital = new() { CurrentHp = enemies[i].Hp, MaxHp = enemies[i].Hp, Flags = HotCreatureFlags.Alive },
        };
        foreach ((HotPowerId id, int amount) in enemies[i].Powers)
        {
            state.Powers[powerCount++] = new HotPower
            {
                PowerDefId = rules.GetPowerDefId(id),
                OwnerSlot = (byte)(3 + i),
                ApplierSlot = 0xFF,
                TargetSlot = 0xFF,
                Amount = amount,
            };
        }
    }
    state.PowerCount = (byte)powerCount;
    return state;
}

static HotRules Rules((int Min, int Max) wriggler = default, (int Min, int Max) fat = default, (int Min, int Max) sneaky = default)
{
    HotPowerId[] powerIds = [.. Enum.GetValues<HotPowerId>().Where(id => id is not HotPowerId.None and not HotPowerId.Count)];
    HotPowerDef[] powers = new HotPowerDef[powerIds.Length + 1];
    ushort[] powerDefIdByPowerId = new ushort[(int)HotPowerId.Count];
    powers[0] = PowerDef(0, HotPowerId.None);
    for (int i = 0; i < powerIds.Length; i++)
    {
        powers[i + 1] = PowerDef((ushort)(i + 1), powerIds[i]);
        powerDefIdByPowerId[(int)powerIds[i]] = (ushort)(i + 1);
    }

    (HotMonsterId Id, (int Min, int Max) Hp)[] monsters =
        [(HotMonsterId.Wriggler, wriggler), (HotMonsterId.FatGremlin, fat), (HotMonsterId.SneakyGremlin, sneaky), (HotMonsterId.Axebot, default)];
    HotMonsterDef[] monsterDefs = new HotMonsterDef[monsters.Length + 1];
    ushort[] monsterDefIdByMonsterId = new ushort[Enum.GetValues<HotMonsterId>().Max(id => (int)id) + 1];
    monsterDefs[0] = MonsterDef(0, HotMonsterId.None, default);
    for (int i = 0; i < monsters.Length; i++)
    {
        monsterDefs[i + 1] = MonsterDef((ushort)(i + 1), monsters[i].Id, monsters[i].Hp);
        monsterDefIdByMonsterId[(int)monsters[i].Id] = (ushort)(i + 1);
    }

    var blank = new Dictionary<string, ushort>();
    return new HotRules
    {
        Cards = [], Powers = powers, Relics = [], Potions = [], Orbs = [], Enchantments = [], Afflictions = [],
        Monsters = monsterDefs, EffectOps = [], MonsterMachines = [], ActiveRelicDefIds = [], ActiveRelics = [],
        StatefulRelicOrder = [], TrackedRelicOrder = [], RelicHooksByBit = [],
        RelicDefIdToStateSlot = new Dictionary<ushort, byte>(), StaticRelicHookMask = 0,
        RulesSnapshot = new HotCombatRulesSnapshot(default, 0, 0UL, null), MaxHandSize = 10,
        EncounterGoldForfeited = false, BaseMaxEnergy = 3, BaseHandDraw = 5, EnemySlotNames = [],
        EnemyMonsterEntries = [], RootPets = [], RootAllyOwnerSlots = [], CoverageManifest = null!,
        CardDefIdByEntry = blank, PowerDefIdByEntry = blank, RelicDefIdByEntry = blank, MonsterDefIdByEntry = blank,
        PowerDefIdByPowerId = powerDefIdByPowerId, MonsterDefIdByMonsterId = monsterDefIdByMonsterId,
    };
}

static HotPowerDef PowerDef(ushort defId, HotPowerId id)
{
    HotPowerCatalogEntry e = HotPowerCatalog.Get(id);
    return new HotPowerDef
    {
        DefId = defId, PowerId = id, Domain = e.Domain, Entry = e.Entry ?? string.Empty, Type = e.Type,
        HookMask = e.HookMask, CanHealPlayer = e.CanHealPlayer, HasRelevantTurnStartAmount = e.HasRelevantTurnStartAmount,
        HasRelevantSkipDurationTick = e.HasRelevantSkipDurationTick, SetupWeight = e.SetupWeight,
        OrderedVarNames = [], DefaultVarValues = [], StackType = e.StackType, InstanceType = e.InstanceType,
    };
}

static HotMonsterDef MonsterDef(ushort defId, HotMonsterId id, (int Min, int Max) hp)
    => new()
    {
        DefId = defId, MonsterId = id, Entry = id.ToString(), TypeName = id.ToString(),
        StateKind = default, MachineIndex = -1, MinInitialHp = hp.Min, MaxInitialHp = hp.Max,
    };
