using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using System.Text.RegularExpressions;

if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: NativeRelicQueryCheck <frozen sts2.dll> <CombatSolver source root>");
    return 2;
}

const string core = "MegaCrit.Sts2.Core.";
const string relicNamespace = core + "Models.Relics";
// Classify each known non-combat use; any new site in any native type is checked.
HashSet<(string Caller, string Relic)> nonCombatQueries =
[
    ("Models.Monsters.ByrdineMonster::SetupSkins", "Byrdine"),
    ("Models.Monsters.Byrdpip::SetupSkins", "Byrdpip"),
    ("Models.Monsters.PaelsLegion::SetupSkins", "PaelsLegion"),
    ("Entities.RestSite.KindleRestSiteOption::OnSelect", "PumpkinCandle"),
    ("Entities.RestSite.LiftRestSiteOption::get_Description", "Girya"),
    ("Entities.RestSite.EvolveRestSiteOption+<OnSelect>d__5::MoveNext", "Byrdpip"),
    ("Entities.RestSite.LiftRestSiteOption+<OnSelect>d__5::MoveNext", "Girya"),
    ("Nodes.Vfx.NByrdpipReadyToEvolveVfx::Create", "Byrdpip"),
    ("Nodes.Events.Custom.NFakeMerchant::_Ready", "FakeMerchantsRug"),
];

string nativePath = Path.GetFullPath(args[0]);
AssemblyLoadContext.Default.Resolving += (context, name) =>
{
    string path = Path.Combine(Path.GetDirectoryName(nativePath)!, name.Name + ".dll");
    return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
};
Assembly native = AssemblyLoadContext.Default.LoadFromAssemblyPath(nativePath);
List<string> nativeQueries = [];
foreach ((string caller, Type relicType, int offset) in ReadNativeQueries(native))
{
    if (relicType.Namespace == relicNamespace && nonCombatQueries.Remove((caller, relicType.Name)))
        continue;

    Console.WriteLine($"native {caller} IL_{offset:X4} -> {relicType}");
    nativeQueries.Add(relicType.FullName ?? relicType.ToString());
}

foreach ((string caller, string relic) in nonCombatQueries)
    Console.Error.WriteLine($"Stale non-combat classification {caller} -> {relic}");

string root = Path.GetFullPath(args[1]);
string[] csharp = ReadModelQueries(root, ["src/HotKernel/Sim"], "*.cs",
    @"\.HasOwnedRelic\s*\(\s*HotRelicId\.(\w+)\s*\)");
string[] rust = ReadModelQueries(root, ["rust/sts2-kernel/src", "rust/sts2-content/src"], "*.rs",
    @"\.has_owned_relic\s*\(\s*RelicId::(\w+)\s*\)");
string[] expected = nativeQueries.Order(StringComparer.Ordinal).ToArray();

// Keep duplicates so an additional native lookup of an already modeled relic still fails.
bool matches = nonCombatQueries.Count == 0 && expected.Length > 0;
foreach ((string model, string[] modeled) in new[] { ("C#", csharp), ("Rust", rust) })
{
    if (expected.SequenceEqual(modeled, StringComparer.Ordinal))
        continue;

    Console.Error.WriteLine($"{model} direct relic lookups: [{string.Join(", ", modeled)}]");
    Console.Error.WriteLine($"Native combat lookups: [{string.Join(", ", expected)}]");
    matches = false;
}

if (matches)
    Console.WriteLine($"Matched {expected.Length} native combat relic lookups in both models.");
return matches ? 0 : 1;

string[] ReadModelQueries(string sourceRoot, string[] folders, string pattern, string query)
    => folders.SelectMany(folder => Directory.EnumerateFiles(
            Path.Combine(sourceRoot, folder), pattern, SearchOption.AllDirectories))
        .SelectMany(path => Regex.Matches(File.ReadAllText(path), query))
        .Select(match => relicNamespace + "." + match.Groups[1].Value)
        .Order(StringComparer.Ordinal).ToArray();

IEnumerable<(string Caller, Type Relic, int Offset)> ReadNativeQueries(Assembly nativeAssembly)
{
    const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic
        | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
    const string nativePlayer = core + "Entities.Players.Player";
    const string nativeRelicModel = core + "Models.RelicModel";
    MethodInfo relicsGetter = nativeAssembly.GetType(nativePlayer, throwOnError: true)!
        .GetProperty("Relics")!.GetMethod!;
    Dictionary<ushort, OpCode> opcodes = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(field => (OpCode)field.GetValue(null)!)
        .ToDictionary(opcode => unchecked((ushort)opcode.Value));

    foreach (Type type in nativeAssembly.GetTypes())
    foreach (MethodBase method in type.GetMethods(flags).Cast<MethodBase>().Concat(type.GetConstructors(flags)))
    {
        string caller = $"{type.FullName}::{method.Name}";
        if (caller.StartsWith(core, StringComparison.Ordinal))
            caller = caller[core.Length..];

        bool readsPlayerRelics = false;
        MethodInfo? relicPredicate = null;
        Type[] typeArgs = type.GetGenericArguments();
        Type[]? methodArgs = (method as MethodInfo)?.GetGenericArguments();
        foreach ((int offset, OpCode opcode, int token) in ReadInstructions(method, opcodes))
        {
            if (readsPlayerRelics && (opcode == OpCodes.Ldftn || opcode == OpCodes.Ldvirtftn)
                && method.Module.ResolveMethod(token, typeArgs, methodArgs) is MethodInfo predicate
                && predicate.ReturnType == typeof(bool)
                && predicate.GetParameters() is [{ ParameterType.FullName: nativeRelicModel }])
            {
                relicPredicate = predicate;
            }

            if (opcode != OpCodes.Call && opcode != OpCodes.Callvirt)
                continue;
            if (method.Module == relicsGetter.Module && token == relicsGetter.MetadataToken)
            {
                readsPlayerRelics = true;
                relicPredicate = null;
                continue;
            }
            // Both GetRelic<T> and Enumerable.Any<RelicModel> are MethodSpec calls.
            if ((token >> 24) != 0x2b
                || method.Module.ResolveMethod(token, typeArgs, methodArgs) is not MethodInfo called)
                continue;
            if (called.DeclaringType?.FullName == nativePlayer && called.Name == "GetRelic")
                yield return (caller, called.GetGenericArguments().Single(), offset);

            if (!readsPlayerRelics || called.DeclaringType != typeof(Enumerable) || called.Name != "Any"
                || called.GetGenericArguments()[0].FullName != nativeRelicModel)
                continue;

            // Roslyn may cache the predicate delegate, but its initialization still names the target method.
            if (relicPredicate is not null && called.GetParameters().Length == 2)
            {
                foreach ((_, OpCode test, int typeToken) in ReadInstructions(relicPredicate, opcodes))
                {
                    if (test == OpCodes.Isinst
                        && relicPredicate.Module.ResolveType(typeToken, relicPredicate.DeclaringType?.GetGenericArguments(),
                            relicPredicate.GetGenericArguments()) is { Namespace: relicNamespace } relic)
                        yield return (caller, relic, offset);
                }
            }
            readsPlayerRelics = false;
            relicPredicate = null;
        }
    }
}

static IEnumerable<(int Offset, OpCode OpCode, int Token)> ReadInstructions(
    MethodBase method, IReadOnlyDictionary<ushort, OpCode> opcodes)
{
    if (method.GetMethodBody()?.GetILAsByteArray() is not { } code)
        yield break;

    for (int position = 0; position < code.Length;)
    {
        int offset = position;
        ushort op = code[position++];
        if (op == 0xfe)
            op = (ushort)(0xfe00 | code[position++]);
        OpCode opcode = opcodes[op];
        int token = opcode.OperandType is OperandType.InlineMethod or OperandType.InlineType
            ? BitConverter.ToInt32(code, position)
            : 0;
        yield return (offset, opcode, token);

        position += opcode.OperandType switch
        {
            OperandType.InlineNone => 0,
            OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
            OperandType.InlineVar => 2,
            OperandType.InlineI8 or OperandType.InlineR => 8,
            OperandType.InlineSwitch => 4 + BitConverter.ToInt32(code, position) * 4,
            _ => 4,
        };
    }
}
