using System.Security.Cryptography;
using CombatSolver.HotKernel;
using CombatSolver.HotSearch;

// Checks for enemies whose own death adds enemies (Infested, Stock, Surprise):
//  1. killing such an enemy must not drop the ongoing score by the HP of what it spawns;
//  2. a defeat that killed such an enemy must rank no worse than one that left it alive at the same remaining work
//     (defeat score and defeat-route order);
//  3. states without such enemies must score and rank exactly as the baseline DLL does
//     (run the baseline once, then pass its fingerprints with --expect-ordinary / --expect-defeat).
// Usage: OfflineSearchHarness [--expect-ordinary <sha256>] [--expect-defeat <sha256>]

string? expectOrdinary = Arg(args, "--expect-ordinary");
string? expectDefeat = Arg(args, "--expect-defeat");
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

// 829 T7 lost either way: keeping the Phrog at 1 HP leaves 1 + Infested 4 (4 x midpoint 20) = 81 HP in 5 enemies,
// killing it leaves the real Wriggler rolls 20 + 21 + 22 + 18 = 81 HP in 4 enemies.
failures += CheckDefeat("Infested 829 T7 defeat", Rules(wriggler: (18, 22)),
    keep: [(1, [(HotPowerId.InfestedPower, 4)])],
    kill: [(20, []), (21, []), (22, []), (18, [])]);

string ordinary = OrdinaryFingerprint();
Console.WriteLine($"ORDINARY_SCORE_SHA256={ordinary}");
if (expectOrdinary != null && ordinary != expectOrdinary)
{
    Console.WriteLine($"FAIL ordinary states: fingerprint differs from baseline {expectOrdinary}");
    failures++;
}

string defeat = OrdinaryDefeatFingerprint();
Console.WriteLine($"ORDINARY_DEFEAT_SHA256={defeat}");
if (expectDefeat != null && defeat != expectDefeat)
{
    Console.WriteLine($"FAIL ordinary defeats: fingerprint differs from baseline {expectDefeat}");
    failures++;
}
Console.WriteLine($"HOT_SEARCH_NODE_SIZE={System.Runtime.CompilerServices.Unsafe.SizeOf<HotSearchNode>()}");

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

static int CheckDefeat(
    string name,
    HotRules rules,
    (int Hp, (HotPowerId Id, int Amount)[] Powers)[] keep,
    (int Hp, (HotPowerId Id, int Amount)[] Powers)[] kill)
{
    int failures = 0;
    HotSearchPolicy policy = Policy(rules);
    foreach (HotEvalMode mode in Enum.GetValues<HotEvalMode>())
    {
        HotSearchNode keepNode = DefeatNode(rules, State(rules, keep, playerHp: 0), mode);
        HotSearchNode killNode = DefeatNode(rules, State(rules, kill, playerHp: 0), mode);
        bool scoreOk = killNode.Score >= keepNode.Score;
        Console.WriteLine($"{(scoreOk ? "PASS" : "FAIL")} {name} score {mode}: keep={keepNode.Score} kill={killNode.Score}");
        int order = HotRouteQuality.Compare(HotRouteQuality.Capture(in killNode, in policy), HotRouteQuality.Capture(in keepNode, in policy), in policy);
        bool orderOk = order <= 0;
        Console.WriteLine($"{(orderOk ? "PASS" : "FAIL")} {name} route order {mode}: Compare(kill, keep)={order} (keep EnemyHp={keepNode.EnemyHp}, kill EnemyHp={killNode.EnemyHp})");
        failures += (scoreOk ? 0 : 1) + (orderOk ? 0 : 1);
    }
    return failures;
}

static string OrdinaryFingerprint()
{
    HotRules rules = Rules();
    Random random = new(830);
    using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    Span<byte> buffer = stackalloc byte[8];
    for (int n = 0; n < 4000; n++)
    {
        CombatHotState state = OrdinaryState(rules, random, defeat: false);
        foreach (HotEvalMode mode in Enum.GetValues<HotEvalMode>())
        {
            BitConverter.TryWriteBytes(buffer, Score(rules, state, mode));
            hash.AppendData(buffer);
        }
    }
    return Convert.ToHexString(hash.GetHashAndReset());
}

// Defeats without enemies that spawn on death: every defeat score, and the defeat-route order of each pair of
// consecutive states (different and equal turns), must match the baseline item by item.
static string OrdinaryDefeatFingerprint()
{
    HotRules rules = Rules();
    HotSearchPolicy policy = Policy(rules);
    Random random = new(831);
    using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    Span<byte> buffer = stackalloc byte[8];
    HotRouteKey[] previous = new HotRouteKey[Enum.GetValues<HotEvalMode>().Length];
    for (int n = 0; n < 4000; n++)
    {
        CombatHotState state = OrdinaryState(rules, random, defeat: true);
        state.PlayerTurnNumber = random.Next(1, 4);
        int m = 0;
        foreach (HotEvalMode mode in Enum.GetValues<HotEvalMode>())
        {
            HotSearchNode node = DefeatNode(rules, state, mode);
            HotRouteKey key = HotRouteQuality.Capture(in node, in policy);
            BitConverter.TryWriteBytes(buffer, node.Score);
            hash.AppendData(buffer);
            if (n > 0)
            {
                BitConverter.TryWriteBytes(buffer, (long)Math.Sign(HotRouteQuality.Compare(in key, in previous[m], in policy)));
                hash.AppendData(buffer);
            }
            previous[m++] = key;
        }
    }
    return Convert.ToHexString(hash.GetHashAndReset());
}

static CombatHotState OrdinaryState(HotRules rules, Random random, bool defeat)
{
    // Every enemy power here either has no AfterDeath hook or one that adds no new enemy.
    HotPowerId[] ordinaryPowers =
    [
        HotPowerId.StrengthPower, HotPowerId.ExplosivePower, HotPowerId.WeakPower, HotPowerId.VulnerablePower,
        HotPowerId.PoisonPower, HotPowerId.DoomPower, HotPowerId.MinionPower, HotPowerId.CrabRagePower,
        HotPowerId.RitualPower, HotPowerId.ArtifactPower, HotPowerId.ReattachPower, HotPowerId.AdaptablePower,
        HotPowerId.IllusionPower,
    ];
    var enemies = new (int, (HotPowerId, int)[])[random.Next(1, 6)];
    for (int e = 0; e < enemies.Length; e++)
    {
        var powers = new (HotPowerId, int)[random.Next(0, 4)];
        for (int p = 0; p < powers.Length; p++)
            powers[p] = (ordinaryPowers[random.Next(ordinaryPowers.Length)], random.Next(1, 12));
        enemies[e] = (random.Next(1, 121), powers);
    }
    return State(rules, enemies, playerHp: defeat ? 0 : random.Next(1, 71), energy: random.Next(0, 4), block: random.Next(0, 31));
}

static long Score(HotRules rules, CombatHotState state, HotEvalMode mode)
{
    HotSearchPolicy policy = Policy(rules);
    HotEvalLookup lookup = new(rules);
    HotFastSummary summary = HotEvaluator.ExtractStage1(in state, in policy);
    if (summary.Outcome != HotCombatOutcome.Ongoing || summary.IsDefeat || summary.IsVictory)
        throw new InvalidOperationException("Check states must be ongoing.");
    HotEvaluator.EvaluateState(in state, null, rules, in policy, in lookup, in summary, 0, 1, mode, out HotEvalFeatures eval);
    return eval.Score;
}

// A defeat leaf as the search stores it: the fields defeat-route order reads, copied from the summary the way
// the solver under test fills them (remaining work when it has the query, board HP before it).
static HotSearchNode DefeatNode(HotRules rules, CombatHotState state, HotEvalMode mode)
{
    HotSearchPolicy policy = Policy(rules);
    HotEvalLookup lookup = new(rules);
    HotFastSummary summary = HotEvaluator.ExtractStage1(in state, in policy);
    if (!summary.IsDefeat)
        throw new InvalidOperationException("Defeat check states must be defeats.");
    HotEvaluator.EvaluateState(in state, null, rules, in policy, in lookup, in summary, 0, 1, mode, out HotEvalFeatures eval);
    object node = new HotSearchNode
    {
        Score = eval.Score,
        PlayerHp = summary.PlayerHp,
        EnemyHp = (int?)typeof(HotFastSummary).GetProperty("RemainingEnemyHp")?.GetValue(summary) ?? summary.EnemyHpSum,
        ActionCount = 1,
        Turn = (byte)Math.Clamp(summary.Turn, 0, byte.MaxValue),
        AliveEnemyCount = summary.AliveEnemyCount,
        RevivingEnemyCount = summary.RevivingEnemyCount,
        Outcome = summary.Outcome,
    };
    if (typeof(HotFastSummary).GetField("PendingDeathSpawns")?.GetValue(summary) is { } pending)
    {
        int units = (int)pending.GetType().GetProperty("Units")!.GetValue(pending)!;
        typeof(HotSearchNode).GetField("PendingSpawnUnits")!.SetValue(node, (byte)Math.Min(units, byte.MaxValue));
    }
    return (HotSearchNode)node;
}

// The policy a combat with these rules gets: it carries the rules for death-spawn work when the solver has that field.
static HotSearchPolicy Policy(HotRules rules)
{
    object policy = default(HotSearchPolicy);
    typeof(HotSearchPolicy).GetField("DeathSpawnRules")?.SetValue(policy, rules);
    return (HotSearchPolicy)policy;
}

static string? Arg(string[] args, string name)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1].ToUpperInvariant() : null;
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
