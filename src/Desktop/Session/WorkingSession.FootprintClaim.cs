using System.IO;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Windows.Inference;
using XXB.Windows.Input;

namespace XXB.Desktop.Session;

internal readonly record struct FootprintClaimPoint(double X, double Y);

internal sealed partial class WorkingSession
{
    private const ushort FootprintClaimLScanCode = 0x26;
    private static readonly WindowRegion FootprintClaimSearchRegion = new(450, 30, 100, 60);
    private readonly InputActionGate fishingInputGate = new();

    internal static async Task ExecuteFootprintClaimSequenceAsync(
        Func<CancellationToken, Task<FootprintClaimPoint?>> findDaily,
        Func<CancellationToken, Task<bool>> tapL,
        Func<double, double, bool> click,
        Func<TimeSpan, CancellationToken, Task> delay,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await findDaily(cancellationToken) is { } daily)
            {
                if (!click(daily.X, daily.Y))
                    throw new InvalidOperationException("点击“每日”图片失败。");
                break;
            }

            if (!await tapL(cancellationToken))
                throw new InvalidOperationException("按下 L 键失败。");
            await delay(TimeSpan.FromMilliseconds(1000), cancellationToken);
        }

        await delay(TimeSpan.FromSeconds(5), cancellationToken);
        if (!click(1630, 780))
            throw new InvalidOperationException("第一次点击奖励位置失败。");
        await delay(TimeSpan.FromMilliseconds(100), cancellationToken);
        if (!click(1630, 780))
            throw new InvalidOperationException("第二次点击奖励位置失败。");
        await delay(TimeSpan.FromSeconds(1), cancellationToken);
        if (!await tapL(cancellationToken))
            throw new InvalidOperationException("领奖结束后按下 L 键失败。");
    }

    private async Task RunScheduledFootprintClaimAsync(CapturedFrame triggerFrame,
        CancellationToken cancellationToken)
    {
        var expectedWindow = triggerFrame.Window;
        var expectedProcess = triggerFrame.ProcessId;
        var templatePath = Path.Combine(AppContext.BaseDirectory, "assets", "templates", "daily.png");
        using var search = new FishingImageSearch(File.ReadAllBytes(templatePath), new ImageSearchOptions());

        CapturedFrame CurrentFrame()
        {
            if (capture.Latest.Frame is not { } frame ||
                frame.Window != expectedWindow || frame.ProcessId != expectedProcess)
                throw new InvalidOperationException("游戏窗口已变化或画面丢失，钓鱼保持暂停。");
            if (!FishingInput.IsForeground(frame))
                throw new InvalidOperationException("游戏窗口不在前台，钓鱼保持暂停。");
            return frame;
        }

        Task<FootprintClaimPoint?> FindDaily(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var frame = CurrentFrame();
            using var image = FishingVision.NativeImage(frame);
            var hit = search.Find(image, FootprintClaimSearchRegion, frame, token);
            if (hit is not { } result)
                return Task.FromResult<FootprintClaimPoint?>(null);
            if (!CaptureCoordinateMapper.TryMapFramePointToReference(frame,
                    result.X + result.Width / 2d, result.Y + result.Height / 2d,
                    out var referenceX, out var referenceY))
                throw new InvalidOperationException("无法映射“每日”图片位置。");
            return Task.FromResult<FootprintClaimPoint?>(new(referenceX, referenceY));
        }

        async Task<bool> TapL(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            _ = CurrentFrame();
            if (!FishingInput.SendKey(FootprintClaimLScanCode, up: false))
                return false;

            var released = false;
            try
            {
                await Task.Delay(80, token);
            }
            finally
            {
                released = FishingInput.SendKey(FootprintClaimLScanCode, up: true);
            }

            return released;
        }

        bool Click(double x, double y) =>
            input.ClickReferencePoint(CurrentFrame(), x, y, safeMode: false);

        await ExecuteFootprintClaimSequenceAsync(FindDaily, TapL, Click,
            (duration, token) => Task.Delay(duration, token), cancellationToken);
    }
}
