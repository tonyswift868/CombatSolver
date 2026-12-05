using CombatSolver;

int failures = 0;
void Check(string name, bool expected, bool observed)
{
    Console.WriteLine($"{(expected == observed ? "PASS" : "FAIL")} {name} expected={expected} observed={observed}");
    if (expected != observed)
        failures++;
}

Check("unset timestamp (now=100000)", false, NativeChoiceGuards.HasChooseCardOpenGateElapsed(0, 100_000));
Check("unset timestamp (now=0)", false, NativeChoiceGuards.HasChooseCardOpenGateElapsed(0, 0));
Check("clock rollback", false, NativeChoiceGuards.HasChooseCardOpenGateElapsed(5_000, 4_999));
Check("same tick", false, NativeChoiceGuards.HasChooseCardOpenGateElapsed(5_000, 5_000));
Check("exactly 350 ms", false, NativeChoiceGuards.HasChooseCardOpenGateElapsed(5_000, 5_350));
Check("just past 350 ms", true, NativeChoiceGuards.HasChooseCardOpenGateElapsed(5_000, 5_351));

TaskCompletionSource locked = new();
TaskCompletionSource replacement = new();
Check("same pending window", true, NativeChoiceGuards.OwnsPendingSelection(locked.Task, locked.Task));
Check("replacement window", false, NativeChoiceGuards.OwnsPendingSelection(locked.Task, replacement.Task));
locked.SetResult();
Check("completed window", false, NativeChoiceGuards.OwnsPendingSelection(locked.Task, locked.Task));

object holder = new();
int probes = 0;
TaskCompletionSource frame = new();
Task<object?> find = NativeChoiceGuards.FindHandHolderAsync<object>(
    () => ValueTask.FromResult(++probes == 1 ? null : holder),
    () => frame.Task, long.MaxValue, CancellationToken.None);
Check("first missing holder waits for the next frame", true, !find.IsCompleted && probes == 1);
frame.SetResult();
Check("second lookup returns the requested holder", true, ReferenceEquals(await find, holder) && probes == 2);
return failures == 0 ? 0 : 1;
