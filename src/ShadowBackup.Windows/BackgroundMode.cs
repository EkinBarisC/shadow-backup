using System.Runtime.InteropServices;

namespace ShadowBackup.Windows;

/// <summary>
/// Background CPU, IO and memory priority for one logical flow of work (ADR 0015: scheduled runs use background
/// priority, manual runs normal priority). Every thread that executes the flow, including thread-pool threads it
/// continues on after an <c>await</c> and the stage tasks it starts, runs in Windows background mode
/// (<c>THREAD_MODE_BACKGROUND_BEGIN</c>) while it does, and returns to normal when it moves on to other work.
/// </summary>
/// <remarks>
/// The flow is tracked by an <see cref="AsyncLocal{T}"/> whose change notification switches the executing thread in and
/// out of background mode whenever the execution context changes, so the priority follows the work, not the thread.
/// </remarks>
public static partial class BackgroundMode
{
    private const int ThreadModeBackgroundBegin = 0x00010000;
    private const int ThreadModeBackgroundEnd = 0x00020000;
    private const int ThreadMemoryPriority = 0;
    private const uint MemoryPriorityVeryLow = 1;

    private static readonly AsyncLocal<bool> InBackground = new(OnFlowChanged);

    /// <summary>Whether the current flow asked for background priority.</summary>
    public static bool IsRequested => InBackground.Value;

    /// <summary>Whether the calling thread runs in background mode now, as Windows reports it (its memory priority is very low).</summary>
    public static bool IsCurrentThreadInBackground =>
        GetThreadInformation(GetCurrentThread(), ThreadMemoryPriority, out var priority, sizeof(uint)) && priority <= MemoryPriorityVeryLow;

    /// <summary>
    /// Runs the rest of the current flow (the calling async method and everything it starts) at background priority.
    /// It ends when the calling async method returns.
    /// </summary>
    public static void EnterForCurrentFlow() => InBackground.Value = true;

    private static void OnFlowChanged(AsyncLocalValueChangedArgs<bool> change)
    {
        if (change.PreviousValue == change.CurrentValue)
        {
            return;
        }

        // Fails harmlessly when the thread already is (or is not) in background mode.
        SetThreadPriority(GetCurrentThread(), change.CurrentValue ? ThreadModeBackgroundBegin : ThreadModeBackgroundEnd);
    }

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetCurrentThread();

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetThreadPriority(IntPtr thread, int priority);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetThreadInformation(IntPtr thread, int informationClass, out uint information, uint size);
}
