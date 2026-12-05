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

    internal static bool IsZeroLossWin(int priorLoss, int projectedLoss, bool qualifiedWin)
        => qualifiedWin && projectedLoss == priorLoss;

    internal static string? ChooseMainStop(bool zeroLoss, bool plateau, bool expired)
        => zeroLoss ? "zero_loss" : plateau ? "two_stagnant_widths" : expired ? "deadline" : null;

    internal static bool CanEnterSurvival(
        bool hasVictory, bool exhaustedAllowedSearch, long expanded, int nodeCeiling, long elapsedMs, long hardDeadlineMs)
        => !hasVictory && !exhaustedAllowedSearch && expanded < nodeCeiling && elapsedMs < hardDeadlineMs;
}
