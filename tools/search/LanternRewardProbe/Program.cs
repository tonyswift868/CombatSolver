using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using Sts2Headless;

internal static class Program
{
    private const string FrozenGameHash = "DDCEB87905B6096DEB7BE975922E24A53992453675DF26DF545B1C46B1826C5D";
    private const string ExpectedPotion = "POWER_POTION";
    private const BindingFlags StaticMethod = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags InstanceMember = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public static int Main(string[] args)
    {
        try
        {
            if (args.Length != 3)
                throw new ArgumentException("Usage: LanternRewardProbe <frozen runtime> <copied event save> <CombatSolver.dll>");

            string runtime = Path.GetFullPath(args[0]);
            string gameFile = Path.Combine(runtime, "sts2.dll");
            using (FileStream game = File.OpenRead(gameFile))
            {
                string hash = Convert.ToHexString(SHA256.HashData(game));
                Require(hash == FrozenGameHash, "Expected the frozen §9 STS2 0.114.0 assembly.");
                Console.WriteLine($"nativeSha256={hash}");
            }

            Environment.SetEnvironmentVariable("STS2_GAME_DIR", runtime);
            string? ritsu = Environment.GetEnvironmentVariable("LANTERN_PROBE_RITSU_DIR");
            if (!string.IsNullOrEmpty(ritsu))
            {
                AssemblyLoadContext.Default.Resolving += (context, name) =>
                {
                    string file = Path.Combine(ritsu, name.Name + ".dll");
                    return File.Exists(file) ? context.LoadFromAssemblyPath(Path.GetFullPath(file)) : null;
                };
            }

            RegisterGameAssemblies();
            return Run(args);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 2;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RegisterGameAssemblies() => GameAssemblies.Register();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(string[] args)
    {
        Bootstrap.Init();
        Vocab.Load(Environment.GetEnvironmentVariable("LANTERN_PROBE_VOCAB"));
        RewardsFlow.AutoGold = false;
        RewardsFlow.AutoRelics = false;

        MethodInfo load = typeof(RunSession).GetMethod("StartFromRecording", StaticMethod)
            ?? throw new MissingMethodException(nameof(RunSession), "StartFromRecording");
        using RunSession session = (RunSession)load.Invoke(null, [File.ReadAllText(args[1]), null])!;
        ChooseEvent(session, 1);
        ChooseEvent(session, 0);
        Decision combatDecision = session.GetDecision();
        Require(combatDecision.Kind == DecisionKind.Combat, "Recording did not reach the combat decision.");
        Player player = RunSession.State.Players.Single();
        CombatRoom room = RunSession.State.CurrentRoom as CombatRoom
            ?? throw new InvalidOperationException("Recording did not reach a combat room.");
        Require(room.Encounter.Id.Entry == "MYSTERIOUS_KNIGHT_EVENT_ENCOUNTER", $"Unexpected encounter {room.Encounter.Id.Entry}.");
        Require(RewardCounter(player) == 145, $"Expected the §9 opening reward counter 145, got {RewardCounter(player)}.");

        JsonElement before = Snapshot(player, room);
        return CheckProduct(args[2], session, combatDecision, player, room, before);
    }

    private static int CheckProduct(
        string productDll,
        RunSession session,
        Decision combatDecision,
        Player player,
        CombatRoom room,
        JsonElement before)
    {
        string dll = Path.GetFullPath(productDll);
        using (FileStream input = File.OpenRead(dll))
            Console.WriteLine($"productSha256={Convert.ToHexString(SHA256.HashData(input))}");

        Assembly product = AssemblyLoadContext.Default.LoadFromAssemblyPath(dll);
        Console.WriteLine($"productMvid={product.ManifestModule.ModuleVersionId}");
        Type outlookType = product.GetType("CombatSolver.PotionRewardOutlook", throwOnError: true)!;
        MethodInfo capture = outlookType.GetMethod("Capture", StaticMethod)
            ?? throw new MissingMethodException(outlookType.FullName, "Capture");
        CombatState combat = player.Creature.CombatState as CombatState
            ?? throw new InvalidOperationException("Expected the native CombatState.");
        object?[] captureArguments = [player, combat, player.Relics.Where(static relic => !relic.IsMelted), null];
        object first = capture.Invoke(null, captureArguments)!;
        ExpectUnchanged("first product capture", before, Snapshot(player, room));
        object second = capture.Invoke(null, captureArguments)!;
        ExpectUnchanged("second product capture", before, Snapshot(player, room));
        Require(first.Equals(second), "Repeated product captures returned different forecasts.");

        string? potion = (string?)Read(outlookType, first, "ForecastPotionId");
        string? forecast = Read(outlookType, first, "Forecast")?.ToString();
        int replacementCredit = (int)Read(outlookType, first, "ReplacementHpCredit")!;
        Log("productForecast", new
        {
            forecast,
            potion,
            dropChance = Read(outlookType, first, "DropChance"),
            replacementCredit,
        });
        CheckOracle(session, combatDecision);
        if (forecast != "Drop" || potion != ExpectedPotion || replacementCredit != 0)
        {
            Console.Error.WriteLine($"REGRESSION: expected Drop/{ExpectedPotion} and zero replacement credit with an empty belt slot. Got {forecast}/{potion}, credit {replacementCredit}.");
            return 1;
        }
        return 0;
    }

    private static void CheckOracle(RunSession session, Decision combatDecision)
    {
        session.Resolve(combatDecision, 74, []);
        Decision rewards = session.GetDecision();
        string[] potions = rewards.Choices
            .Select(choice => ((choice.A as PotionReward)?.Potion ?? choice.A as MegaCrit.Sts2.Core.Models.PotionModel)?.Id.Entry)
            .OfType<string>()
            .ToArray();
        int[] gold = rewards.Choices.Select(choice => choice.A).OfType<GoldReward>()
            .Select(reward => reward.Amount).Order().ToArray();
        int counter = RewardCounter(RunSession.State.Players.Single());
        Log("nativeOracle", new { decision = rewards.Kind.ToString(), potions, gold, counter });
        Require(rewards.Kind == DecisionKind.Rewards && potions.SequenceEqual([ExpectedPotion])
            && gold.SequenceEqual([7, 15]) && counter == 159, "Native payout did not match the frozen §9 evidence.");
    }

    private static JsonElement Snapshot(Player player, CombatRoom room)
    {
        room.ExtraRewards.TryGetValue(player, out List<Reward>? extras);
        var manager = RunManager.Instance;
        return JsonSerializer.SerializeToElement(new
        {
            rewardRng = NativeJson(player.PlayerRng.Rewards.ToSerializable()),
            allPlayerRng = NativeJson(player.PlayerRng.ToSerializable()),
            runRng = NativeJson(player.RunState.Rng.ToSerializable()),
            potionOdds = player.PlayerOdds.PotionReward.CurrentValue,
            deck = player.Deck.Cards.Select(card => new { identity = RuntimeHelpers.GetHashCode(card), data = NativeJson(card.ToSerializable()) }),
            potions = player.PotionSlots.Select(potion => potion?.Id.Entry),
            tooth = player.Relics.OfType<PaelsTooth>().Select(relic => relic.SerializableCards.Select(NativeJson)),
            room = RuntimeHelpers.GetHashCode(room),
            extraRewards = extras?.Select(reward => new
            {
                identity = RuntimeHelpers.GetHashCode(reward),
                kind = reward.GetType().FullName,
                populated = reward.IsPopulated,
                gold = (reward as GoldReward)?.Amount,
                potion = (reward as PotionReward)?.Potion?.Id.Entry,
            }),
            synchronizer = RuntimeHelpers.GetHashCode(manager.RewardsSetSynchronizer),
            rewardIds = manager.RewardsSetSynchronizer.GetNextRewardIds().ToArray(),
        });
    }

    private static JsonElement NativeJson<T>(T model)
        => JsonSerializer.SerializeToElement(model, JsonSerializationUtility.GetTypeInfo(model));

    private static int RewardCounter(Player player) => player.PlayerRng.Rewards.ToSerializable().counter;

    private static void ChooseEvent(RunSession session, int index)
    {
        Decision decision = session.GetDecision();
        Require(decision.Kind == DecisionKind.Event && index < decision.Choices.Count,
            $"Expected an event choice at index {index}, now {decision.Kind}.");
        session.Choose(decision, index);
    }

    private static object? Read(Type type, object instance, string property)
        => (type.GetProperty(property, InstanceMember)
            ?? throw new MissingMemberException(type.FullName, property)).GetValue(instance);

    private static void ExpectUnchanged(string operation, JsonElement before, JsonElement after)
    {
        if (JsonElement.DeepEquals(before, after))
        {
            Console.WriteLine($"stateUnchanged={operation}");
            return;
        }

        Log("stateBefore", before);
        Log("stateAfter", after);
        throw new InvalidOperationException($"Live probe state changed during {operation}.");
    }

    private static void Log<T>(string label, T data) => Console.WriteLine($"{label}={JsonSerializer.Serialize(data)}");

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
