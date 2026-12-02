namespace Broiler.Data.Core;

// External observer code runs after commit. Propagate its context to callbacks that delegate work to another task.
internal static class RecordObserverScope
{
    private static readonly AsyncLocal<int> Depth = new();

    internal static bool IsActive => Depth.Value != 0;
    internal static void Enter() => Depth.Value++;
    internal static void Exit() => Depth.Value--;
}
