using XXB.Core.Abstractions;
using XXB.Windows.Inference;
using XXB.Windows.Input;
using XXB.Windows.Ocr;

namespace XXB.Desktop.Session;

/// <summary>
/// 月/季卡跳过：独立线程，随钓鱼模块启停。
/// 05:59:50 开始每 100ms 搜月卡、季卡或奖励跳过提示，并全屏 OCR；命中或超时后按两次 Esc。
/// 搜索期间不打断钓鱼的其他动作。
/// </summary>
internal sealed class MonthCardWorker : IDisposable
{
    private static readonly TimeSpan ScanInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan OcrScanInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan SearchWindow = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan SearchTimeout = TimeSpan.FromMinutes(4);
    private static readonly TimeSpan ForegroundWait = TimeSpan.FromSeconds(10);
    private const int OcrDetectionDimension = 960;
    private const int EscapeScanCode = 0x01;

    private readonly Func<CapturedFrame?> frameProvider;
    private readonly Func<FishingVision?> visionProvider;
    private readonly Func<bool> safeMode;
    private readonly InputActionGate? inputGate;
    private readonly Action<string> log;
    private readonly string ocrModelDirectory;
    private readonly CancellationToken cancellationToken;
    private readonly Thread thread;
    private bool skipActive;
    private bool disposed;

    public MonthCardWorker(Func<CapturedFrame?> frameProvider, Func<FishingVision?> visionProvider,
        Func<bool> safeMode, Action<string> log, string ocrModelDirectory, CancellationToken cancellationToken,
        InputActionGate? inputGate = null)
    {
        this.frameProvider = frameProvider;
        this.visionProvider = visionProvider;
        this.safeMode = safeMode;
        this.inputGate = inputGate;
        this.log = log;
        this.ocrModelDirectory = ocrModelDirectory;
        this.cancellationToken = cancellationToken;
        thread = new Thread(Run) { IsBackground = true, Name = "XXB month card" };
        thread.Start();
    }

    /// <summary>跳过动作进行中：主循环应停 WASD，其他动作照常。</summary>
    public bool SkipActive => Volatile.Read(ref skipActive);

    private void Run()
    {
        var nextAt = NextScanAt(DateTime.Now);
        var searching = false;
        var timeoutAt = DateTime.MinValue;
        OcrScanner? ocrScanner = null;

        void ResetOcr()
        {
            ocrScanner?.Dispose();
            ocrScanner = null;
        }

        try
        {
            while (!cancellationToken.IsCancellationRequested && !Volatile.Read(ref disposed))
            {
                try
                {
                    if (inputGate?.IsPaused == true)
                    {
                        Wait(100);
                        continue;
                    }

                    var now = DateTime.Now;
                    if (!searching)
                    {
                        if (now >= nextAt && now < nextAt + SearchWindow)
                        {
                            ResetOcr();
                            searching = true;
                            timeoutAt = nextAt + SearchTimeout;
                            ocrScanner = new OcrScanner(frameProvider, safeMode, ocrModelDirectory, log);
                            log($"月/季卡跳过：{now:HH:mm:ss} 开始搜索");
                        }
                        else
                        {
                            Wait(500);
                            continue;
                        }
                    }

                    if (safeMode())
                    {
                        Wait(500);
                        continue;
                    }

                    if (now >= timeoutAt)
                    {
                        log($"月/季卡跳过：{now:HH:mm:ss} 搜索超时，执行跳过");
                        ResetOcr();
                        ExecuteSkip();
                        searching = false;
                        nextAt = NextScanAt(DateTime.Now.Add(SearchWindow));
                        continue;
                    }

                    if (frameProvider() is { } frame)
                    {
                        if (visionProvider() is { } vision && vision.DetectMonthCard(frame))
                        {
                            log($"月/季卡跳过：{now:HH:mm:ss} 检测到卡片或奖励提示，执行跳过");
                            ResetOcr();
                            ExecuteSkip();
                            searching = false;
                            nextAt = NextScanAt(DateTime.Now.Add(SearchWindow));
                            continue;
                        }
                    }

                    var matchedCharacter = ocrScanner?.TakeMatch() ?? default;
                    if (matchedCharacter != default)
                    {
                        log($"月/季卡跳过：{now:HH:mm:ss} 全屏 OCR 识别到“{matchedCharacter}”，执行跳过");
                        ResetOcr();
                        ExecuteSkip();
                        searching = false;
                        nextAt = NextScanAt(DateTime.Now.Add(SearchWindow));
                        continue;
                    }

                    Wait((int)ScanInterval.TotalMilliseconds);
                }
                catch (Exception error)
                {
                    log($"月/季卡跳过失败：{error.GetBaseException().Message}");
                    Wait(1000);
                }
            }
        }
        finally
        {
            ResetOcr();
        }
    }

    private sealed class OcrScanner : IDisposable
    {
        private readonly Func<CapturedFrame?> frameProvider;
        private readonly Func<bool> safeMode;
        private readonly string modelDirectory;
        private readonly Action<string> log;
        private readonly Thread thread;
        private int stopped;
        private int matchedCharacter;

        public OcrScanner(Func<CapturedFrame?> frameProvider, Func<bool> safeMode,
            string modelDirectory, Action<string> log)
        {
            this.frameProvider = frameProvider;
            this.safeMode = safeMode;
            this.modelDirectory = modelDirectory;
            this.log = log;
            thread = new Thread(Run) { IsBackground = true, Name = "XXB month card OCR" };
            thread.Start();
        }

        public char TakeMatch() => (char)Interlocked.Exchange(ref matchedCharacter, 0);

        private void Run()
        {
            PaddleTextRecognizer? recognizer = null;
            try
            {
                recognizer = new PaddleTextRecognizer(modelDirectory);
                var nextScanAt = DateTime.MinValue;
                var lastFrameSequence = long.MinValue;
                while (Volatile.Read(ref stopped) == 0)
                {
                    if (!safeMode() && DateTime.Now >= nextScanAt && frameProvider() is { } frame &&
                        frame.Sequence != lastFrameSequence)
                    {
                        lastFrameSequence = frame.Sequence;
                        var text = recognizer.Recognize(frame, WindowRegion.Full, OcrDetectionDimension);
                        nextScanAt = DateTime.Now + OcrScanInterval;
                        var matched = text.FirstOrDefault(character => character is '天' or '奇' or '宝');
                        if (matched != default)
                        {
                            Interlocked.Exchange(ref matchedCharacter, matched);
                            return;
                        }
                    }

                    Thread.Sleep(100);
                }
            }
            catch (Exception error)
            {
                log($"月/季卡跳过：全屏 OCR 失败，本轮继续使用图片搜索：{error.GetBaseException().Message}");
            }
            finally
            {
                recognizer?.Dispose();
            }
        }

        public void Dispose() => Interlocked.Exchange(ref stopped, 1);
    }

    private void ExecuteSkip()
    {
        Volatile.Write(ref skipActive, true);
        try
        {
            // 给主循环一拍时间松掉 WASD，再发 Esc。
            Wait(80);
            var deadline = DateTime.Now + ForegroundWait;
            var warned = false;
            while (!cancellationToken.IsCancellationRequested && DateTime.Now < deadline)
            {
                if (frameProvider() is { } frame && FishingInput.IsForeground(frame))
                    break;
                if (!warned && frameProvider() is not null)
                {
                    warned = true;
                    log("月/季卡已出现，等待游戏回到前台");
                }
                Wait(500);
            }

            if (cancellationToken.IsCancellationRequested)
                return;

            if (!SendEscape())
                return;
            Wait(1500);
            if (!cancellationToken.IsCancellationRequested)
                SendEscape();
        }
        finally
        {
            Volatile.Write(ref skipActive, false);
        }
    }

    private bool SendEscape()
    {
        bool Send()
        {
            if (!FishingInput.SendKey(EscapeScanCode, up: false))
                return false;
            try
            {
                Wait(80);
                return !cancellationToken.IsCancellationRequested;
            }
            finally
            {
                FishingInput.SendKey(EscapeScanCode, up: true);
            }
        }

        if (inputGate is null)
            return Send();
        return inputGate.TryRun(Send, out var sent) && sent;
    }

    private void Wait(int milliseconds) => cancellationToken.WaitHandle.WaitOne(milliseconds);

    private static DateTime NextScanAt(DateTime now)
    {
        var today = now.Date.AddHours(5).AddMinutes(59).AddSeconds(50);
        return now < today + SearchWindow ? today : today.AddDays(1);
    }

    public void Dispose()
    {
        Volatile.Write(ref disposed, true);
        if (!thread.Join(TimeSpan.FromSeconds(2)))
        {
            // 线程卡在 Esc 等待时也要尽量松键，避免残留。
            if (inputGate is null)
                FishingInput.SendKey(EscapeScanCode, up: true);
            else
                inputGate.TryRun(() => FishingInput.SendKey(EscapeScanCode, up: true), allowWhenPaused: true);
        }
    }
}
