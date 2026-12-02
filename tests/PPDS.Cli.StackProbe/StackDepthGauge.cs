using System.Runtime.CompilerServices;

namespace PPDS.Cli.StackProbe;

/// <summary>
/// Measures how much stack the current thread can use: descend in 4 KB frames until the runtime's own check
/// (<see cref="RuntimeHelpers.TryEnsureSufficientExecutionStack"/>) says the stack is nearly used up, and
/// return the distance from the first frame. The thread's stack is that plus the runtime's reserve (about 128 KB).
/// </summary>
internal static unsafe class StackDepthGauge
{
    private const int Frame = 4096;

    public static long UsableBytes()
    {
        byte top = 0;
        return Descend(&top);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [SkipLocalsInit]
    private static long Descend(byte* top)
    {
        byte* frame = stackalloc byte[Frame];
        Touch(frame);
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
            return top - frame;
        return Descend(top);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Touch(byte* p) => p[0] = 1;
}
