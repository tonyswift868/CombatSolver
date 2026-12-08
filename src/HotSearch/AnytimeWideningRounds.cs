namespace CombatSolver.HotSearch;

internal struct AnytimeWideningRounds
{
    private int _unimprovedCompletedRounds;

    public bool Observe(bool complete, bool improved)
    {
        if (improved)
            _unimprovedCompletedRounds = 0;
        else if (complete)
            _unimprovedCompletedRounds++;
        return _unimprovedCompletedRounds >= 2;
    }

    // A zero-loss win that spends an optional paid potion is not yet unimprovable: the route comparator
    // still ranks an equal-loss win with fewer paid potions above it, so only a potion-free one stops the search.
    internal static bool IsZeroLossWin(int priorLoss, int projectedLoss, bool qualifiedWin, int optionalPaidPotions)
        => qualifiedWin && projectedLoss == priorLoss && optionalPaidPotions == 0;

    internal static string? ChooseMainStop(bool zeroLoss, bool plateau, bool expired)
        => zeroLoss ? "zero_loss" : plateau ? "two_stagnant_widths" : expired ? "deadline" : null;

    internal static bool CanEnterSurvival(
        bool hasVictory, bool exhaustedAllowedSearch, long expanded, int nodeCeiling, long elapsedMs, long hardDeadlineMs)
        => !hasVictory && !exhaustedAllowedSearch && expanded < nodeCeiling && elapsedMs < hardDeadlineMs;
}
