using System.Reflection;
using CombatSolver;
using CombatSolver.HotSearch;

Console.WriteLine(typeof(HotSearchCoordinator).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);
SolverSearchProfile profile = SolverSearchProfile.Wide(640, 520_000);
HotPassOutcome beamPruned = default(HotPassOutcome) with
{
    StopReason = SearchStopReason.PrunedFrontierExhausted,
    Stats = new HotWaveStats { HitBeamLimit = true },
};
var widened = HotSearchCoordinator.WidenAfter(profile, in beamPruned, 1_920, false);
Require(widened is { BeamWidth: 960, MaxExpandedNodes: 780_000 }, "beam width and proportional node limit");
Require(HotSearchCoordinator.WidenAfter(profile, in beamPruned, 640, false) is null, "width ceiling");

HotPassOutcome withNodeAndChoicePressure = beamPruned with
{
    Stats = new HotWaveStats { HitBeamLimit = true, HitParentLimit = true, HitHandChoiceLimit = true },
};
var moreChoices = HotSearchCoordinator.WidenAfter(profile, in withNodeAndChoicePressure, 1_920, false);
Require(moreChoices is { BeamWidth: 640, MaxExpandedNodes: 1_040_000 }
    && moreChoices.MaxHandChoiceBranchesPerAction == profile.MaxHandChoiceBranchesPerAction + 8,
    "node and hand limits increase before beam width");

HotPassOutcome interrupted = beamPruned with { StopReason = SearchStopReason.TimeLimit };
Require(HotSearchCoordinator.WidenAfter(profile, in interrupted, 1_920, false) is null, "interrupted round");
HotPassOutcome ranOutOfRoom = withNodeAndChoicePressure with
{
    Stats = new HotWaveStats { HitBeamLimit = true, PackedStateLimitReached = true },
};
Require(HotSearchCoordinator.WidenAfter(profile, in ranOutOfRoom, 1_920, false) is null, "packed-state capacity");
Require(!HotSearchCoordinator.CanCertifyPortfolioPass(true, true, true, false)
    && HotSearchCoordinator.CanCertifyPortfolioPass(true, true, true, true)
    && !HotSearchCoordinator.CanCertifyPortfolioPass(false, true, true, true),
    "only lossless exhaustion of an applicable space can certify");

Console.WriteLine($"beam={widened!.BeamWidth}/{widened.MaxExpandedNodes} "
    + $"node_choice={moreChoices!.BeamWidth}/{moreChoices.MaxExpandedNodes}/{moreChoices.MaxHandChoiceBranchesPerAction} "
    + "interrupted=false capacity=false certification=lossless_applicable_space");

static void Require(bool condition, string label)
{
    if (!condition)
        throw new InvalidOperationException(label);
}
