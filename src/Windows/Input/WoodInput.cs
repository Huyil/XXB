using System.Diagnostics;
using System.Runtime.InteropServices;
using XXB.Core.Abstractions;
using XXB.Core.Woodcutting;
using XXB.Windows.Capture;

namespace XXB.Windows.Input;

/// <summary>
/// 砍树输入：支持多键并发按住（方向键 + W 脉冲）、长按左键，
/// 失焦、暂停、取消时立即抬起所有物理按下的键，避免角色继续跑动。
/// </summary>
public sealed class WoodInput(WindowIdentity target, Func<bool> isPaused, Action togglePause,
    Action stop, Action<string?> setWaiting) : IWoodInput
{
    private const int PauseKey = 0x78;
    private const int StopKey = 0x79;
    private const int EscapeKey = 0x1B;
    private const ushort PickupScanCode = 0x21; // F

    private static readonly Dictionary<WoodKey, ushort> ScanCodes = new()
    {
        [WoodKey.Forward] = 0x11,  // W
        [WoodKey.Backward] = 0x1F, // S
        [WoodKey.Left] = 0x1E,     // A
        [WoodKey.Right] = 0x20     // D
    };

    private readonly HashSet<WoodKey> logical = [];
    private readonly HashSet<WoodKey> physical = [];
    private nint window;
    private uint processId;
    private long? lastSearch;
    private bool pauseDown = IsDown(PauseKey);
    private bool stopDown = IsDown(StopKey);
    private bool escapeDown = IsDown(EscapeKey);
    private bool chopLogical;
    private bool chopPhysical;
    private bool pickupLogical;
    private bool pickupPhysical;
    private string? waiting;

    public async Task PressAsync(WoodKey key, CancellationToken cancellationToken)
    {
        await WaitReadyAsync(cancellationToken);
        logical.Add(key);
        if (physical.Add(key))
            Verify(FishingInput.SendKey(ScanCodes[key], up: false));
    }

    public Task ReleaseAsync(WoodKey key, CancellationToken cancellationToken)
    {
        logical.Remove(key);
        if (physical.Remove(key))
            Verify(FishingInput.SendKey(ScanCodes[key], up: true));
        return Task.CompletedTask;
    }

    public Task ReleaseAllAsync(CancellationToken cancellationToken)
    {
        logical.Clear();
        pickupLogical = false;
        ReleasePhysical();
        return Task.CompletedTask;
    }

    public async Task PressChopAsync(CancellationToken cancellationToken)
    {
        await WaitReadyAsync(cancellationToken);
        chopLogical = true;
        if (!chopPhysical)
        {
            Verify(FishingInput.SendMouse(2));
            chopPhysical = true;
        }
    }

    public Task ReleaseChopAsync(CancellationToken cancellationToken)
    {
        chopLogical = false;
        if (chopPhysical)
        {
            Verify(FishingInput.SendMouse(4));
            chopPhysical = false;
        }
        return Task.CompletedTask;
    }

    public async Task HoldPickupAsync(int milliseconds, CancellationToken cancellationToken)
    {
        await WaitReadyAsync(cancellationToken);
        pickupLogical = true;
        try
        {
            ResumePickupPhysical();
            await DelayAsync(milliseconds, cancellationToken);
        }
        finally
        {
            pickupLogical = false;
            if (pickupPhysical)
            {
                FishingInput.SendKey(PickupScanCode, up: true);
                pickupPhysical = false;
            }
        }
    }

    public async Task MoveMouseAsync(int deltaX, int deltaY, CancellationToken cancellationToken)
    {
        var distance = Math.Max(Math.Abs(deltaX), Math.Abs(deltaY));
        if (distance == 0)
            return;

        const int maximumStep = 8;
        const int stepDelay = 8;
        var steps = (distance + maximumStep - 1) / maximumStep;
        var movedX = 0;
        var movedY = 0;

        for (var step = 1; step <= steps; step++)
        {
            await WaitReadyAsync(cancellationToken);
            var targetX = (int)Math.Round((double)deltaX * step / steps);
            var targetY = (int)Math.Round((double)deltaY * step / steps);
            var error = FishingInput.MoveRelativeMouse(targetX - movedX, targetY - movedY);
            if (error != 0)
                throw new InvalidOperationException($"鼠标移动发送失败（Win32 错误 {error}）。");

            movedX = targetX;
            movedY = targetY;
            if (step < steps)
                await DelayAsync(stepDelay, cancellationToken);
        }
    }

    public async Task MoveMouseImmediatelyAsync(int deltaX, int deltaY, CancellationToken cancellationToken)
    {
        if (deltaX == 0 && deltaY == 0)
            return;

        await WaitReadyAsync(cancellationToken);
        var error = FishingInput.MoveRelativeMouse(deltaX, deltaY);
        if (error != 0)
            throw new InvalidOperationException($"鼠标移动发送失败（Win32 错误 {error}）。");
    }

    /// <summary>等待期间持续校验前台与暂停状态；失焦或暂停的时间不计入时长。</summary>
    public async Task DelayAsync(int milliseconds, CancellationToken cancellationToken)
    {
        var clock = new Stopwatch();
        while (clock.ElapsedMilliseconds < milliseconds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Ready(cancellationToken))
            {
                clock.Stop();
                SuspendPhysical();
                await Task.Delay(40, cancellationToken);
                continue;
            }

            ResumePhysical();
            clock.Start();
            var remaining = milliseconds - (int)clock.ElapsedMilliseconds;
            if (remaining <= 0)
                break;
            try
            {
                await Task.Delay((int)Math.Min(12, remaining), cancellationToken);
            }
            finally
            {
                clock.Stop();
            }
        }
    }

    private async Task WaitReadyAsync(CancellationToken cancellationToken)
    {
        while (!Ready(cancellationToken))
        {
            SuspendPhysical();
            SetWaiting(isPaused() ? "已暂停" : window == 0 ? "等待目标窗口" : "等待目标窗口回到前台");
            await Task.Delay(40, cancellationToken);
        }
        ResumePhysical();
        SetWaiting(null);
    }

    /// <summary>失焦或暂停时抬起所有物理按下的键，但保留逻辑意图，恢复后重新按下。</summary>
    private void SuspendPhysical()
    {
        foreach (var key in physical)
            FishingInput.SendKey(ScanCodes[key], up: true);
        physical.Clear();
        if (chopPhysical)
        {
            FishingInput.SendMouse(4);
            chopPhysical = false;
        }
        if (pickupPhysical)
        {
            FishingInput.SendKey(PickupScanCode, up: true);
            pickupPhysical = false;
        }
    }

    private void ResumePhysical()
    {
        foreach (var key in logical)
            if (physical.Add(key))
                Verify(FishingInput.SendKey(ScanCodes[key], up: false));
        if (chopLogical && !chopPhysical)
        {
            Verify(FishingInput.SendMouse(2));
            chopPhysical = true;
        }
        ResumePickupPhysical();
    }

    private void ResumePickupPhysical()
    {
        if (pickupLogical && !pickupPhysical)
        {
            Verify(FishingInput.SendKey(PickupScanCode, up: false));
            pickupPhysical = true;
        }
    }

    private void ReleasePhysical()
    {
        SuspendPhysical();
    }

    private bool Ready(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsTarget())
        {
            window = 0;
            if (lastSearch is null || Stopwatch.GetElapsedTime(lastSearch.Value).TotalMilliseconds >= 500)
            {
                lastSearch = Stopwatch.GetTimestamp();
                window = WindowFinder.Resolve(target);
                WindowFinder.GetProcessId(window, out processId);
            }
        }

        var foreground = IsTarget() && GetForegroundWindow() == window;
        var pause = IsDown(PauseKey);
        var end = IsDown(StopKey);
        var escape = IsDown(EscapeKey);
        if (end && !stopDown || foreground && escape && !escapeDown)
            stop();
        else if (pause && !pauseDown)
            togglePause();
        pauseDown = pause;
        stopDown = end;
        escapeDown = escape;
        cancellationToken.ThrowIfCancellationRequested();
        return foreground && !isPaused();
    }

    private bool IsTarget()
    {
        if (!WindowFinder.IsVisibleWindow(window))
            return false;
        WindowFinder.GetProcessId(window, out var actual);
        return actual != 0 && actual == processId;
    }

    private void SetWaiting(string? value)
    {
        if (waiting == value)
            return;
        waiting = value;
        setWaiting(value);
    }

    private static void Verify(bool sent)
    {
        if (!sent)
            throw new InvalidOperationException("游戏输入发送失败，请检查运行权限。");
    }

    private static bool IsDown(int key) => GetAsyncKeyState(key) < 0;

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
}
