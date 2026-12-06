using System.Runtime.InteropServices;

namespace Tonewise.Audio;

/// <summary>
/// Registers the current audio thread with Windows Multimedia Class Scheduler Service (MMCSS)
/// under the <c>"Pro Audio"</c> profile to guarantee real-time scheduling priority and prevent
/// buffer underruns during high CPU/IO load. Safely no-ops on restricted or non-Windows hosts.
/// </summary>
public sealed class MmcssThreadGuard : IDisposable
{
    public const int AvrtPriorityHigh = 1;
    public const int AvrtPriorityCritical = 2;

    private IntPtr _handle;
    private int _disposed;

    public bool IsRegistered => _handle != IntPtr.Zero;

    private MmcssThreadGuard(IntPtr handle)
    {
        _handle = handle;
    }

    public static MmcssThreadGuard RegisterProAudio(int priority = AvrtPriorityHigh) =>
        Register("Pro Audio", priority);

    public static MmcssThreadGuard Register(string taskName, int priority = AvrtPriorityHigh)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(taskName))
        {
            return new MmcssThreadGuard(IntPtr.Zero);
        }

        try
        {
            uint taskIndex = 0;
            IntPtr h = AvSetMmThreadCharacteristicsW(taskName, ref taskIndex);
            if (h != IntPtr.Zero)
            {
                _ = AvSetMmThreadPriority(h, priority);
                return new MmcssThreadGuard(h);
            }
        }
        catch
        {
            // avrt.dll unavailable or permission restricted — degrade gracefully
        }

        return new MmcssThreadGuard(IntPtr.Zero);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        IntPtr h = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (h != IntPtr.Zero)
        {
            try
            {
                _ = AvRevertMmThreadCharacteristics(h);
            }
            catch
            {
                // Ignore revert errors on thread teardown
            }
        }
    }

    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

    [DllImport("avrt.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AvSetMmThreadPriority(IntPtr avrtHandle, int priority);

    [DllImport("avrt.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AvRevertMmThreadCharacteristics(IntPtr avrtHandle);
}
