namespace CombatSolver;

internal static class NativeChoiceGuards
{
    private const ulong ChooseCardMinimumOpenMilliseconds = 350;
    public const long HandCardHolderRetryMilliseconds = 2_000;

    public static bool HasChooseCardOpenGateElapsed(ulong openedAtTicks, ulong nowTicks)
        => openedAtTicks > 0
            && nowTicks >= openedAtTicks
            && nowTicks - openedAtTicks > ChooseCardMinimumOpenMilliseconds;

    public static bool OwnsPendingSelection(Task? locked, Task? current)
        => locked is { IsCompleted: false } && ReferenceEquals(locked, current);

    public static async Task<T?> FindHandHolderAsync<T>(
        Func<ValueTask<T?>> findHolder, Func<Task> nextFrame, long deadline, CancellationToken token)
        where T : class
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            T? holder = await findHolder();
            if (holder != null || Environment.TickCount64 >= deadline)
                return holder;
            await nextFrame();
        }
    }
}
