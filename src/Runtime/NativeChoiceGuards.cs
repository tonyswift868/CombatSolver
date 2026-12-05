namespace CombatSolver;

internal static class NativeChoiceGuards
{
    private const ulong ChooseCardMinimumOpenMilliseconds = 350;

    public static bool HasChooseCardOpenGateElapsed(ulong openedAtTicks, ulong nowTicks)
        => nowTicks - openedAtTicks > ChooseCardMinimumOpenMilliseconds;

    public static bool OwnsPendingSelection(Task? locked, Task? current)
        => locked is { IsCompleted: false } && ReferenceEquals(locked, current);

    public static async Task<T?> FindHandHolderAsync<T>(
        Func<ValueTask<T?>> findHolder, Func<Task> nextFrame, long deadline, CancellationToken token)
        where T : class
        => await findHolder();
}
