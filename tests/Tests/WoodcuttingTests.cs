using System.IO;
using System.Windows.Input;
using NUnit.Framework;
using XXB.Core.Woodcutting;
using XXB.Desktop.Session;
using XXB.Windows.Storage;

namespace XXB.Tests;

[TestFixture]
public sealed class WoodcuttingTests
{
    [Test]
    public void Signed_distance_is_positive_below_the_fitted_line()
    {
        var line = new PitLineFit(0, 960, 500, 1, 0, -100, 100);
        Assert.That(WoodRoute.SignedDistance(line, 960, 640), Is.EqualTo(140).Within(0.001));
        Assert.That(WoodRoute.SignedDistance(line, 960, 360), Is.EqualTo(-140).Within(0.001));
        Assert.That(WoodRoute.SignedDistance(line, 960, 500), Is.EqualTo(0).Within(0.001));
    }

    [Test]
    public void Invalid_options_are_rejected_before_any_input()
    {
        var input = new FakeInput();
        var vision = new NullVision();
        foreach (var options in new[]
                 {
                     new WoodOptions(Rows: 0),
                     new WoodOptions(Columns: 0),
                     new WoodOptions(RisePulse: 0),
                     new WoodOptions(RowAdvance: 0),
                     new WoodOptions(BaselineDistance: -1),
                     new WoodOptions(ChopHold: 0)
                 })
        {
            Assert.That(options.IsValid, Is.False, options.ToString());
            Assert.ThrowsAsync<ArgumentException>(() => WoodRoute.RunAsync(
                options, input, vision, new WoodViewport(960, 680), (_, _) => { }, CancellationToken.None));
        }

        Assert.That(input.Actions, Is.Empty);
    }

    [Test]
    public void Cancelled_route_releases_the_chop_button()
    {
        using var cancellation = new CancellationTokenSource();
        var input = new FakeInput { OnChop = cancellation.Cancel };
        Assert.ThrowsAsync<OperationCanceledException>(() => WoodRoute.RunAsync(
            new WoodOptions(Rows: 2, Columns: 2), input, new NullVision(), new WoodViewport(960, 680),
            (_, _) => { }, cancellation.Token));

        Assert.That(input.Actions, Does.Contain("chop-down"));
        Assert.That(input.Actions, Does.Contain("chop-up"));
    }

    [Test]
    public void First_row_moves_right_and_releases_direction_and_forward_after_chop_press()
    {
        var world = new SimWorld(columns: 2);
        var input = new FakeInput(world);
        var progress = new List<(int, int)>();
        var options = new WoodOptions(Rows: 1, Columns: 2, RisePulse: 300, ChopHold: 2000);

        WoodRoute.RunAsync(options, input, new SimVision(world), new WoodViewport(960, 680),
            (row, tree) => progress.Add((row, tree)), CancellationToken.None).GetAwaiter().GetResult();

        Assert.That(progress, Is.EqualTo(new[] { (1, 1), (1, 2) }));
        var pressed = input.Actions.IndexOf("+Right");
        Assert.That(pressed, Is.GreaterThanOrEqualTo(0), "第一行应向右行进");
        var pulse = input.Actions.IndexOf("+Forward");
        var secondChop = input.Actions.LastIndexOf("chop-down");
        Assert.That(pulse, Is.GreaterThan(pressed).And.LessThan(secondChop), "W 脉冲应在第二次左键之前");
        Assert.That(input.Actions.IndexOf("-Right"), Is.GreaterThan(secondChop), "左键按下后才松开方向键");
        Assert.That(input.Actions.IndexOf("-Forward"), Is.GreaterThan(secondChop), "左键按下后才松开 W");
        Assert.That(input.Actions.LastIndexOf("chop-up"),
            Is.GreaterThan(input.Actions.IndexOf("-Forward")), "方向键和 W 松开后仍长按鼠标");
        Assert.That(world.Held, Is.Empty);
    }

    [Test]
    public void Pickup_enabled_waits_after_the_first_chop_before_starting_the_movement_loop()
    {
        var world = new SimWorld(columns: 2);
        var input = new FakeInput(world);
        var pickupWait = false;

        WoodRoute.RunAsync(new WoodOptions(Rows: 1, Columns: 2, PickupEnabled: true), input,
            new SimVision(world), new WoodViewport(960, 680), (_, _) => { }, CancellationToken.None,
            _ =>
            {
                pickupWait = true;
                input.Actions.Add("pickup-detected");
                return Task.CompletedTask;
            }).GetAwaiter().GetResult();

        var firstChopUp = input.Actions.IndexOf("chop-up");
        var pickupDetected = input.Actions.IndexOf("pickup-detected");
        var firstMovement = input.Actions.IndexOf("+Right");
        Assert.That(pickupWait, Is.True);
        Assert.That(pickupDetected, Is.GreaterThan(firstChopUp));
        Assert.That(firstMovement, Is.GreaterThan(pickupDetected));
    }

    [Test]
    public void Row_changes_alternate_alignment_and_wait_for_real_pits_before_using_the_new_line()
    {
        var world = new SimWorld(columns: 3) { PredictionPollsBeforeReal = 20 };
        var input = new FakeInput(world);

        WoodRoute.RunAsync(new WoodOptions(Rows: 3, Columns: 1), input, new SimVision(world),
            new WoodViewport(960, 640), (_, _) => { }, CancellationToken.None).GetAwaiter().GetResult();

        var rowTwoShift = input.Actions.IndexOf("+Right");
        var rowTwoForward = input.Actions.IndexOf("+Forward", rowTwoShift);
        var rowTwoAlign = input.Actions.IndexOf("+Right", rowTwoForward);
        var rowTwoChop = input.Actions.IndexOf("chop-down", rowTwoForward);
        var rowThreeShift = input.Actions.IndexOf("+Left", rowTwoChop);
        var rowThreeForward = input.Actions.IndexOf("+Forward", rowThreeShift);
        var rowThreeAlign = input.Actions.IndexOf("+Left", rowThreeForward);

        Assert.That(rowTwoShift, Is.GreaterThanOrEqualTo(0), "第二行应先按 D 向右侧移");
        Assert.That(rowTwoForward, Is.GreaterThan(rowTwoShift), "第二行应在 D 侧移后按 W");
        Assert.That(rowTwoAlign, Is.GreaterThan(rowTwoForward), "第二行应再向右微调到右侧边缘坑框外侧");
        Assert.That(rowThreeShift, Is.GreaterThan(rowTwoChop), "第三行应反向先按 A 侧移");
        Assert.That(rowThreeForward, Is.GreaterThan(rowThreeShift), "第三行应在 A 侧移后按 W");
        Assert.That(rowThreeAlign, Is.GreaterThan(rowThreeForward), "第三行应反向向左微调到左侧边缘坑框外侧");
        Assert.That(input.Actions.IndexOf("-Right", rowTwoAlign), Is.GreaterThan(rowTwoAlign),
            "第二行每次横移短按后要松开方向键");
        Assert.That(input.Actions.IndexOf("delay:16", input.Actions.IndexOf("-Right", rowTwoAlign)),
            Is.GreaterThan(input.Actions.IndexOf("-Right", rowTwoAlign)), "第二行短按后等待新检测帧再判断");
        Assert.That(input.Actions.IndexOf("-Left", rowThreeAlign), Is.GreaterThan(rowThreeAlign),
            "第三行每次横移短按后要松开方向键");
        Assert.That(input.Actions.IndexOf("delay:16", input.Actions.IndexOf("-Left", rowThreeAlign)),
            Is.GreaterThan(input.Actions.IndexOf("-Left", rowThreeAlign)), "第三行短按后等待新检测帧再判断");
        Assert.That(input.DirectionPresses.Select(press => press.WasPredictionOnly),
            Is.All.False, "进入横向对齐前应等待新行真实坑框");
        Assert.That(input.ChopOffsets[1], Is.EqualTo(-110).Within(10), "人物应在第二行最右坑框右侧约110px");
        Assert.That(input.ChopOffsets[2], Is.EqualTo(110).Within(10), "人物应在第三行最左坑框左侧约110px");
        Assert.That(rowTwoChop, Is.GreaterThan(rowTwoAlign));
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void Legacy_options_and_hotkey_load_and_explicitly_cleared_hotkey_stays_cleared()
    {
        var root = Path.Combine(AppContext.BaseDirectory, $"wood-settings-test-{Guid.NewGuid():N}");
        var store = new PortableStore(root);
        Directory.CreateDirectory(store.DataDirectory);
        var xml = Path.Combine(store.DataDirectory, "wood-settings.xml");
        var hotkey = Path.Combine(store.DataDirectory, "wood-hotkey.txt");
        try
        {
            File.WriteAllText(xml, "<WoodSettings><Rows>4</Rows><Columns>3</Columns><TurnDelay>0</TurnDelay></WoodSettings>");
            File.WriteAllText(hotkey, "D1 None");
            // 旧版 TurnDelay 已随路线重写废弃，不再参与迁移。
            var expected = new WoodOptions(Rows: 4, Columns: 3);

            using (var session = new WorkingSession(store))
            {
                Assert.That(session.WoodOptions, Is.EqualTo(expected));
                Assert.That(session.GetModuleHotkey(ModuleId.Wood), Is.EqualTo(new ModuleHotkey(Key.D1, ModifierKeys.None)));
                session.SetModuleHotkey(ModuleId.Wood, null);
                session.SetSafeMode(true);
                session.SetModuleRunning(ModuleId.Wood, true);
                Assert.That(session.GetModule(ModuleId.Wood).IsRunning, Is.False);
            }

            using var restored = new WorkingSession(store);
            Assert.That(restored.WoodOptions, Is.EqualTo(expected));
            Assert.That(restored.GetModuleHotkey(ModuleId.Wood), Is.Null);
        }
        finally
        {
            File.Delete(xml);
            File.Delete(hotkey);
            foreach (var file in Directory.EnumerateFiles(store.DataDirectory, "*", SearchOption.AllDirectories))
                File.Delete(file);
            foreach (var directory in Directory.EnumerateDirectories(store.DataDirectory, "*", SearchOption.AllDirectories)
                .OrderByDescending(path => path.Length))
                Directory.Delete(directory);
            Directory.Delete(store.DataDirectory);
            Directory.Delete(root);
        }
    }

    private sealed class FakeInput(SimWorld? world = null) : IWoodInput
    {
        public List<string> Actions { get; } = [];
        public List<double> ChopOffsets { get; } = [];
        public List<(WoodKey Key, bool WasPredictionOnly)> DirectionPresses { get; } = [];
        public HashSet<WoodKey> Held => world?.Held ?? fallback;
        public Action? OnChop { get; set; }
        private readonly HashSet<WoodKey> fallback = [];

        public Task PressAsync(WoodKey key, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Held.Add(key);
            if (key is WoodKey.Left or WoodKey.Right && world is not null)
                DirectionPresses.Add((key, world.PredictionOnly));
            Actions.Add($"+{key}");
            return Task.CompletedTask;
        }

        public Task ReleaseAsync(WoodKey key, CancellationToken cancellationToken)
        {
            Held.Remove(key);
            Actions.Add($"-{key}");
            return Task.CompletedTask;
        }

        public Task ReleaseAllAsync(CancellationToken cancellationToken)
        {
            Held.Clear();
            Actions.Add("release-all");
            return Task.CompletedTask;
        }

        public Task PressChopAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (world is not null)
                ChopOffsets.Add(world.NearestPitOffset);
            Actions.Add("chop-down");
            OnChop?.Invoke();
            return Task.CompletedTask;
        }

        public Task ReleaseChopAsync(CancellationToken cancellationToken)
        {
            Actions.Add("chop-up");
            return Task.CompletedTask;
        }

        public Task DelayAsync(int milliseconds, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Actions.Add($"delay:{milliseconds}");
            world?.Advance(milliseconds);
            return Task.CompletedTask;
        }
    }

    private sealed class NullVision : IWoodVision
    {
        public WoodScene? Scene => null;
    }

    /// <summary>一行坑位的简单世界：坑位等距排列，按住左右方向键时人物以 1px/ms 平移。</summary>
    private sealed class SimWorld(int columns)
    {
        private const double FeetX = 960;
        private const double PitSpacing = 300;

        public HashSet<WoodKey> Held { get; } = [];
        public double PlayerX { get; private set; } = PitSpacing / 2;
        public long Clock { get; private set; }
        public bool PredictionOnly { get; private set; }
        public int PredictionPollsBeforeReal { get; set; } = 3;
        public double NearestPitOffset => Build().Pits
            .MinBy(pit => Math.Abs(pit.CenterX - FeetX))!.CenterX - FeetX;
        private bool awaitingRealObservation;
        private int predictionPolls;

        public void Advance(int milliseconds)
        {
            var direction = 0;
            if (Held.Contains(WoodKey.Right)) direction++;
            if (Held.Contains(WoodKey.Left)) direction--;
            PlayerX += direction * milliseconds;
            Clock += milliseconds;
            if (Held.Contains(WoodKey.Forward) && milliseconds >= 1000)
            {
                PredictionOnly = true;
                awaitingRealObservation = true;
                predictionPolls = 0;
            }
            else if (awaitingRealObservation)
            {
                predictionPolls++;
                if (predictionPolls >= PredictionPollsBeforeReal)
                {
                    PredictionOnly = false;
                    awaitingRealObservation = false;
                }
            }
        }

        public WoodScene Build()
        {
            var pits = new List<WoodPit>(columns);
            for (var index = 0; index < columns; index++)
                pits.Add(new WoodPit(FeetX + index * PitSpacing - PlayerX, 640, 120, 60, PredictionOnly));
            return new WoodScene(pits, new PitLineFit(0, 960, 500, 1, 0, -400, 400), Clock);
        }
    }

    private sealed class SimVision(SimWorld world) : IWoodVision
    {
        public WoodScene? Scene => world.Build();
    }
}
