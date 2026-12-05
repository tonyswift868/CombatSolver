namespace CombatSolver;

internal sealed record SearchWideningOptions(
    int NormalSeconds = 5,
    int EliteSeconds = 5,
    int BossSeconds = 30,
    int? FixedWidth = null)
{
    public long MainBudgetMilliseconds(bool bossEncounter, bool eliteEncounter, long hardMs, long baselineMs)
    {
        int seconds = bossEncounter ? BossSeconds : eliteEncounter ? EliteSeconds : NormalSeconds;
        return Math.Min(Math.Min(hardMs, baselineMs), seconds * 1_000L);
    }
}
