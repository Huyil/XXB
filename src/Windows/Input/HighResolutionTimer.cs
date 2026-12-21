using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace XXB.Windows.Input;

internal sealed class HighResolutionTimer : WaitHandle
{
    private const uint CreateHighResolution = 0x2;
    private const uint TimerAccess = 0x00100002;
    private readonly CancellationToken cancellationToken;
    private readonly WaitHandle[] waitHandles;

    internal HighResolutionTimer(CancellationToken cancellationToken)
    {
        this.cancellationToken = cancellationToken;
        SafeWaitHandle = CreateWaitableTimerEx(IntPtr.Zero, null, CreateHighResolution, TimerAccess);
        if (SafeWaitHandle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            Dispose();
            throw new Win32Exception(error, "无法创建高精度按键计时器。");
        }
        waitHandles = [this, cancellationToken.WaitHandle];
    }

    internal void WaitUntil(long timestamp)
    {
        var spinTicks = Stopwatch.Frequency / 1000;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = timestamp - Stopwatch.GetTimestamp();
            if (remaining <= 0)
                return;
            if (remaining <= spinTicks)
            {
                Thread.SpinWait(32);
                continue;
            }

            // Relative due times use negative 100 ns units; Stopwatch supplies the deadline.
            var dueTime = -Math.Max(1,
                (long)((remaining - spinTicks) * 10_000_000d / Stopwatch.Frequency));
            if (!SetWaitableTimerEx(SafeWaitHandle, ref dueTime, 0,
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法设置高精度按键计时器。");
            WaitAny(waitHandles);
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateWaitableTimerExW",
        CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeWaitHandle CreateWaitableTimerEx(
        IntPtr attributes, string? name, uint flags, uint desiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimerEx(
        SafeWaitHandle timer, ref long dueTime, int period, IntPtr completionRoutine,
        IntPtr argument, IntPtr wakeContext, uint tolerableDelay);
}
