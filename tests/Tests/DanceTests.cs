using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NUnit.Framework;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Desktop.Session;
using XXB.Desktop.Controls;
using XXB.Desktop.ViewModels;
using XXB.Desktop.Views;
using XXB.Windows.Audio;
using XXB.Windows.Inference;
using XXB.Windows.Storage;

[TestFixture]
public sealed class DanceTests
{
    private static long Milliseconds(double value) =>
        (long)Math.Round(value * Stopwatch.Frequency / 1000);

    [Test]
    public void Timeline_grows_while_recording_and_restarts_at_the_formal_start()
    {
        var sequence = new DanceSequence();
        Assert.That(sequence.GetTimelineSnapshot(Milliseconds(500)), Is.Null);
        sequence.BeginRecording(Milliseconds(1000));
        sequence.Record(new(DanceDirection.Left, Milliseconds(1500), .9));
        var recording = sequence.GetTimelineSnapshot(Milliseconds(2500))!;
        Assert.That(recording.IsRecording, Is.True);
        Assert.That(recording.DurationTicks, Is.EqualTo(Milliseconds(1500)));
        Assert.That(recording.PositionTicks, Is.EqualTo(Milliseconds(1500)));
        Assert.That(recording.Notes.Single().OffsetTicks, Is.EqualTo(Milliseconds(500)));

        sequence.BeginPlayback(Milliseconds(4000));
        var start = sequence.GetTimelineSnapshot(Milliseconds(4000))!;
        var playing = sequence.GetTimelineSnapshot(Milliseconds(5125))!;
        Assert.That(start.PositionTicks, Is.Zero);
        Assert.That(playing.IsRecording, Is.False);
        Assert.That(playing.DurationTicks, Is.EqualTo(Milliseconds(3000)));
        Assert.That(playing.PositionTicks, Is.EqualTo(Milliseconds(1125)));
        Assert.That(sequence.GetTimelineSnapshot(Milliseconds(3500))!.PositionTicks, Is.Zero);
    }

    [Test]
    public void Timeline_retains_the_full_duration_after_the_last_key()
    {
        var sequence = new DanceSequence();
        sequence.BeginRecording(Milliseconds(1000));
        sequence.Record(new(DanceDirection.Up, Milliseconds(1100), .9));
        sequence.BeginPlayback(Milliseconds(5000));
        sequence.AdvanceAudio(Milliseconds(5000));
        Assert.That(sequence.IsComplete, Is.True);
        var afterLastKey = sequence.GetTimelineSnapshot(Milliseconds(7000))!;
        Assert.That(afterLastKey.PositionTicks, Is.EqualTo(Milliseconds(2000)));
        Assert.That(afterLastKey.DurationTicks, Is.EqualTo(Milliseconds(4000)));
        var finished = sequence.GetTimelineSnapshot(Milliseconds(15000))!;
        Assert.That(finished.PositionTicks, Is.EqualTo(finished.DurationTicks));
    }

    [Test]
    public void Timeline_snapshots_preserve_late_notes_and_survive_the_next_round()
    {
        var sequence = new DanceSequence();
        sequence.BeginRecording(Milliseconds(1000));
        sequence.Record(new(DanceDirection.Left, Milliseconds(1500), .9));
        var first = sequence.GetTimelineSnapshot(Milliseconds(2000))!;
        sequence.BeginPlayback(Milliseconds(3000));
        sequence.Record(new(DanceDirection.Right, Milliseconds(2900), .9));
        var late = sequence.GetTimelineSnapshot(Milliseconds(3100))!;
        Assert.That(first.Notes, Has.Count.EqualTo(1));
        Assert.That(late.Notes, Has.Count.EqualTo(2));
        Assert.That(late.Notes[1].OffsetTicks, Is.EqualTo(Milliseconds(1900)));
        Assert.That(sequence.GetTimelineSnapshot(Milliseconds(3200))!.Notes, Is.SameAs(late.Notes));
        Assert.Throws<NotSupportedException>(() =>
            ((IList<DanceNote>)late.Notes).Add(new(DanceDirection.Up, 0)));

        sequence.BeginRecording(Milliseconds(4000));
        var nextRound = sequence.GetTimelineSnapshot(Milliseconds(4000))!;
        Assert.That(nextRound.IsRecording, Is.True);
        Assert.That(nextRound.Notes, Is.Empty);
        Assert.That(nextRound.PositionTicks, Is.Zero);
        Assert.That(late.Notes, Has.Count.EqualTo(2));
    }

    [Test]
    public void Direction_adjustment_updates_playback_and_timeline_without_changing_preview_snapshots()
    {
        var sequence = new DanceSequence();
        sequence.BeginRecording(Milliseconds(1000));
        sequence.Record(new(DanceDirection.Right, Milliseconds(1200), .9));
        sequence.Record(new(DanceDirection.Up, Milliseconds(1260), .9));
        sequence.Record(new(DanceDirection.Left, Milliseconds(1320), .9));
        var preview = sequence.GetTimelineSnapshot(Milliseconds(1800))!;
        sequence.BeginPlayback(Milliseconds(2000));
        sequence.SetPlaybackOffsets(20, -100);

        var playback = sequence.GetPlaybackNotes(out _);
        Assert.That(playback.Select(note => note.Direction),
            Is.EqualTo(new[] { DanceDirection.Up, DanceDirection.Right, DanceDirection.Left }));
        Assert.That(playback.Select(note => note.OffsetTicks),
            Is.EqualTo(new[] { 180, 220, 340 }.Select(value => Milliseconds(value))));
        Assert.That(sequence.GetTimelineSnapshot(Milliseconds(2300))!.Notes, Is.SameAs(playback));
        Assert.That(preview.Notes.Select(note => note.OffsetTicks),
            Is.EqualTo(new[] { 200, 260, 320 }.Select(value => Milliseconds(value))));

        sequence.Record(new(DanceDirection.Up, Milliseconds(1500), .9));
        Assert.That(sequence.GetPlaybackNotes(out _)[^1].OffsetTicks, Is.EqualTo(Milliseconds(420)));
        sequence.SetPlaybackOffsets(20, -100);
        Assert.That(sequence.GetPlaybackNotes(out _)[^1].OffsetTicks, Is.EqualTo(Milliseconds(420)),
            "applying the same settings again must not accumulate offsets");
        Assert.That(playback, Has.Count.EqualTo(3));

        sequence.BeginRecording(Milliseconds(3000));
        sequence.Record(new(DanceDirection.Up, Milliseconds(3500), .9));
        Assert.That(sequence.GetTimelineSnapshot(Milliseconds(3600))!.Notes[0].OffsetTicks,
            Is.EqualTo(Milliseconds(500)), "each new preview uses the original audio timing");
    }

    [Test]
    public void Adjusted_timeline_clamps_early_notes_and_extends_to_include_delayed_notes()
    {
        var sequence = new DanceSequence();
        sequence.BeginRecording(Milliseconds(1000));
        sequence.Record(new(DanceDirection.Right, Milliseconds(1010), .9));
        sequence.Record(new(DanceDirection.Up, Milliseconds(1990), .9));
        sequence.BeginPlayback(Milliseconds(2000));
        sequence.SetPlaybackOffsets(-50, 200);
        var timeline = sequence.GetTimelineSnapshot(Milliseconds(3100))!;
        Assert.That(timeline.Notes.Select(note => note.OffsetTicks),
            Is.EqualTo(new[] { 0L, Milliseconds(1140) }));
        Assert.That(timeline.DurationTicks, Is.EqualTo(Milliseconds(1140)));
        Assert.That(timeline.PositionTicks, Is.EqualTo(Milliseconds(1100)));
    }

    [Test]
    public async Task Timeline_snapshots_can_be_read_while_audio_appends_notes()
    {
        var sequence = new DanceSequence();
        sequence.BeginRecording(0);
        var writer = Task.Run(() =>
        {
            for (var index = 0; index < 300; index++)
                sequence.Record(new(DanceDirection.Left, Milliseconds(index + 1), .9));
        });
        for (var index = 0; index < 300; index++)
        {
            var timeline = sequence.GetTimelineSnapshot(Milliseconds(1000))!;
            Assert.That(timeline.Notes.Select(note => note.OffsetTicks).ToArray(),
                Is.Ordered.Ascending);
        }
        await writer;
        Assert.That(sequence.GetTimelineSnapshot(Milliseconds(1000))!.Notes, Has.Count.EqualTo(300));
    }

    [TestCase(340, true, 100)]
    [TestCase(340, false, 100)]
    [TestCase(760, true, 100)]
    [TestCase(760, false, 100)]
    [TestCase(1280, false, 100)]
    [TestCase(462, false, 70)]
    [TestCase(990, false, 150)]
    [Apartment(ApartmentState.STA)]
    public void Timeline_renders_recording_and_playback_at_supported_widths(
        int width, bool recording, int scalePercent)
    {
        DanceNote[] notes =
        [
            new(DanceDirection.Left, Milliseconds(200)),
            new(DanceDirection.Left, Milliseconds(240)),
            new(DanceDirection.Up, Milliseconds(800)),
            new(DanceDirection.Right, Milliseconds(840)),
            new(DanceDirection.Right, Milliseconds(1800)),
            new(DanceDirection.Up, Milliseconds(2600))
        ];
        var position = Milliseconds(recording ? 1250 : 1725);
        var visibleNotes = recording
            ? notes.Where(note => note.OffsetTicks <= position).ToArray()
            : notes;
        var view = new DanceTimelineOverlayView
        {
            Appearance = DanceOverlayOptions.Default with { ScalePercent = scalePercent },
            Snapshot = new(recording ? position : Milliseconds(3000), position, recording, visibleNotes)
        };
        var root = new Grid();
        root.Children.Add(view);
        root.Measure(new System.Windows.Size(width, 260));
        root.Arrange(new System.Windows.Rect(0, 0, width, 260));
        root.UpdateLayout();
        Assert.That(view.ActualWidth, Is.EqualTo(width));
        Assert.That(view.Height, Is.EqualTo(64 * scalePercent / 100d));
        Assert.That(view.TranslatePoint(new System.Windows.Point(), root).X, Is.GreaterThanOrEqualTo(0));
        Assert.That(view.IsHitTestVisible, Is.False);
        Assert.That(view.Focusable, Is.False);

        var bitmap = new RenderTargetBitmap(width, 260, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var pixels = new byte[width * 260 * 4];
        bitmap.CopyPixels(pixels, width * 4, 0);
        Assert.That(pixels.Where((_, index) => index % 4 == 3).Count(alpha => alpha > 0),
            Is.GreaterThan(view.ActualWidth * view.ActualHeight * .8));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var path = Path.Combine(TestContext.CurrentContext.TestDirectory,
            $"dance-timeline-{width}-{scalePercent}-{(recording ? "recording" : "playback")}.png");
        using (var stream = File.Create(path))
            encoder.Save(stream);
        TestContext.AddTestAttachment(path);

        view.Snapshot = null;
        root.UpdateLayout();
        var cleared = new RenderTargetBitmap(width, 260, 96, 96, PixelFormats.Pbgra32);
        cleared.Render(root);
        cleared.CopyPixels(pixels, width * 4, 0);
        Assert.That(pixels.All(value => value == 0), Is.True,
            "clearing the sequence removes every visible timeline pixel");
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void Timeline_fill_tracks_playback_and_resets_for_the_next_preview()
    {
        const int width = 760;
        const int height = 260;
        var view = new DanceTimelineOverlayView();
        var root = new Grid();
        root.Children.Add(view);
        root.Measure(new System.Windows.Size(width, height));
        root.Arrange(new System.Windows.Rect(0, 0, width, height));
        root.UpdateLayout();

        var half = RenderAt(1500, false);
        Assert.That(IsProgressFilled(half, 330), Is.True);
        Assert.That(IsProgressFilled(half, 600), Is.False);
        var reset = RenderAt(0, true);
        Assert.That(IsProgressFilled(reset, 330), Is.False);
        Assert.That(IsProgressFilled(reset, 600), Is.False);

        byte[] RenderAt(int milliseconds, bool recording)
        {
            view.Snapshot = new(Milliseconds(3000), Milliseconds(milliseconds), recording, []);
            root.UpdateLayout();
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(root);
            var pixels = new byte[width * height * 4];
            bitmap.CopyPixels(pixels, width * 4, 0);
            return pixels;
        }

        static bool IsProgressFilled(byte[] pixels, int x)
        {
            const int y = 130;
            var offset = (y * width + x) * 4;
            return pixels[offset + 1] > pixels[offset] * 1.3;
        }
    }

    [TestCase(340, 6)]
    [TestCase(340, 20)]
    [TestCase(660, 12)]
    public void Timeline_close_notes_share_one_row_and_retain_original_time_ticks(int width, int count)
    {
        var track = new System.Windows.Rect(18, 44, width - 36, 68);
        var notes = Enumerable.Range(0, count).Select(index =>
            new DanceNote((DanceDirection)(index % 3), Milliseconds(index * 5))).ToArray();
        var markers = DanceTimelineOverlayView.LayoutNotes(notes, track, 3);
        Assert.That(markers.Select(marker => marker.Note), Is.EqualTo(notes));
        Assert.That(markers.All(marker => marker.Center.Y == 78), Is.True);
        foreach (var marker in markers)
        {
            Assert.That(marker.Center.X - marker.Size / 2, Is.GreaterThanOrEqualTo(track.Left));
            Assert.That(marker.Center.X + marker.Size / 2, Is.LessThanOrEqualTo(track.Right));
            var expected = Math.Clamp(track.Left + track.Width *
                marker.Note.OffsetTicks / Stopwatch.Frequency / 3d, track.Left + 1, track.Right - 1);
            Assert.That(marker.TimeX, Is.EqualTo(expected).Within(.001));
        }
        for (var index = 1; index < markers.Length; index++)
            Assert.That(markers[index].Center.X - markers[index - 1].Center.X,
                Is.GreaterThanOrEqualTo(markers[index].Size + 1.99));
    }

    [TestCase("Left", -3, 6, 3, 6)]
    [TestCase("Up", 6, -3, 6, 3)]
    [TestCase("Right", 3, 6, -3, 6)]
    [Apartment(ApartmentState.STA)]
    public void Timeline_arrows_are_centered_and_point_in_the_expected_direction(
        string direction, int wingX, int wingY, int emptyX, int emptyY)
    {
        const int width = 340;
        const int height = 64;
        var view = new DanceTimelineOverlayView
        {
            Appearance = DanceOverlayOptions.Default with
            {
                BackgroundColorKey = "charcoal",
                ArrowColorKey = "white"
            },
            Snapshot = new(Milliseconds(4000), 0, false,
                [new(Enum.Parse<DanceDirection>(direction), Milliseconds(1000))])
        };
        view.Measure(new System.Windows.Size(width, height));
        view.Arrange(new System.Windows.Rect(0, 0, width, height));
        view.UpdateLayout();
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view);
        var pixels = new byte[width * height * 4];
        bitmap.CopyPixels(pixels, width * 4, 0);
        Assert.That(IsArrow(0, 0), Is.True, "arrow fills the center of its circular marker");
        Assert.That(IsArrow(wingX, wingY), Is.True, "expected arrowhead wing is visible");
        Assert.That(IsArrow(emptyX, emptyY), Is.False, "opposite side remains outside the arrowhead");

        bool IsArrow(int x, int y)
        {
            var offset = ((32 + y) * width + 96 + x) * 4;
            return pixels[offset] > 170 || pixels[offset + 1] > 170 || pixels[offset + 2] > 170;
        }
    }

    [TestCase(1)]
    [TestCase(1.25)]
    [TestCase(1.5)]
    [TestCase(2)]
    public void Timeline_window_stays_bottom_centered_and_fits_narrow_game_windows(double scale)
    {
        var client = new FrameBounds(640, 100, 1920, 1080);
        var bounds = DanceTimelineOverlayWindow.CalculateBounds(client, scale, default);
        Assert.That(bounds.Width, Is.EqualTo((int)Math.Round(660 * scale)));
        Assert.That(bounds.Height, Is.EqualTo((int)Math.Round(84 * scale)));
        Assert.That(bounds.X, Is.EqualTo(client.X + (client.Width - bounds.Width) / 2));
        Assert.That(bounds.Bottom, Is.EqualTo(client.Bottom - (int)Math.Round(24 * scale)));
        var narrow = new FrameBounds(100, 150, (int)(340 * scale), (int)(400 * scale));
        bounds = DanceTimelineOverlayWindow.CalculateBounds(narrow, scale, default);
        Assert.That(bounds.Width, Is.EqualTo((int)Math.Round(304 * scale)));
        bounds = DanceTimelineOverlayWindow.CalculateBounds(narrow, scale,
            new System.Windows.Vector(-10000, 10000));
        Assert.That(bounds.X, Is.EqualTo(narrow.X));
        Assert.That(bounds.Bottom, Is.EqualTo(narrow.Bottom));
    }

    [TestCase(.7)]
    [TestCase(1.5)]
    public void Timeline_window_scales_both_dimensions_and_preserves_drag_offsets(double visualScale)
    {
        var client = new FrameBounds(100, 150, 1920, 1080);
        var initial = DanceTimelineOverlayWindow.CalculateBounds(client, 1.25, default, visualScale);
        var moved = DanceTimelineOverlayWindow.CalculateBounds(client, 1.25,
            new System.Windows.Vector(80, -40), visualScale);
        Assert.That(initial.Width, Is.EqualTo((int)Math.Round(660 * 1.25 * visualScale)));
        Assert.That(initial.Height, Is.EqualTo((int)Math.Round(84 * 1.25 * visualScale)));
        Assert.That(moved.X - initial.X, Is.EqualTo(100));
        Assert.That(moved.Y - initial.Y, Is.EqualTo(-50));
    }

    [Test]
    public void Dance_appearance_normalizes_ranges_and_invalid_palette_keys()
    {
        var options = new DanceOverlayOptions(-1, "unknown", "unknown", "unknown", 20, "unknown", 999)
            .Normalize();
        Assert.That(options.OpacityPercent, Is.Zero);
        Assert.That(options.ScalePercent, Is.EqualTo(150));
        Assert.That(options.BorderWidth, Is.EqualTo(5));
        Assert.That(options.BackgroundColorKey, Is.EqualTo(DanceOverlayOptions.Default.BackgroundColorKey));
        Assert.That(options.ArrowColorKey, Is.EqualTo(DanceOverlayOptions.Default.ArrowColorKey));
        Assert.That(options.ProgressColorKey, Is.EqualTo(DanceOverlayOptions.Default.ProgressColorKey));
        Assert.That(options.BorderColorKey, Is.EqualTo(DanceOverlayOptions.Default.BorderColorKey));
        Assert.That(options.Normalize(), Is.SameAs(options));
    }

    [TestCase(-175, -35)]
    [TestCase(215, 45)]
    [Apartment(ApartmentState.STA)]
    public void Dance_settings_persist_independently_with_legacy_defaults(
        int playbackOffsetMilliseconds, int upOffsetMilliseconds)
    {
        var root = Path.Combine(TestContext.CurrentContext.TestDirectory, $"dance-settings-{Guid.NewGuid():N}");
        var store = new PortableStore(root);
        var runningOptions = RunningOverlayOptions.Default with { OpacityPercent = 65, BackgroundColorKey = "blue" };
        var danceOptions = new DanceOverlayOptions(48, "charcoal", "white", "pink", 3, "warm", 130);
        try
        {
            store.Write("config/settings.json", new { RunningOverlayAppearance = runningOptions });
            using (var session = new WorkingSession(store))
            {
                Assert.That(session.DanceOverlayEnabled, Is.True);
                Assert.That(session.DanceOverlayAppearance, Is.EqualTo(DanceOverlayOptions.Default));
                Assert.That(session.DancePlaybackOffsetMilliseconds, Is.Zero);
                Assert.That(session.DanceUpOffsetMilliseconds, Is.Zero);
                Assert.That(session.DanceKeyPressMilliseconds, Is.EqualTo(40));
                Assert.That(session.DanceKeyReleaseMilliseconds, Is.EqualTo(20));
                session.SetDanceOverlayEnabled(false);
                session.SetDanceOverlayAppearance(danceOptions);
                session.SetDancePlaybackOffsetMilliseconds(playbackOffsetMilliseconds);
                session.SetDanceUpOffsetMilliseconds(upOffsetMilliseconds);
                session.SetDanceKeyPressMilliseconds(65);
                session.SetDanceKeyReleaseMilliseconds(25);
                Assert.That(session.RunningOverlayAppearance, Is.EqualTo(runningOptions));
            }
            using var restored = new WorkingSession(store);
            Assert.That(restored.DanceOverlayEnabled, Is.False);
            Assert.That(restored.DanceOverlayAppearance, Is.EqualTo(danceOptions));
            Assert.That(restored.DancePlaybackOffsetMilliseconds, Is.EqualTo(playbackOffsetMilliseconds));
            Assert.That(restored.DanceUpOffsetMilliseconds, Is.EqualTo(upOffsetMilliseconds));
            Assert.That(restored.DanceKeyPressMilliseconds, Is.EqualTo(65));
            Assert.That(restored.DanceKeyReleaseMilliseconds, Is.EqualTo(25));
            Assert.That(restored.RunningOverlayAppearance, Is.EqualTo(runningOptions));
            var json = store.Read<JsonElement>("config/settings.json");
            Assert.That(json.GetProperty("DanceOverlayEnabled").GetBoolean(), Is.False);
            Assert.That(json.GetProperty("DancePlaybackOffsetMilliseconds").GetInt32(),
                Is.EqualTo(playbackOffsetMilliseconds));
            Assert.That(json.GetProperty("DanceUpOffsetMilliseconds").GetInt32(),
                Is.EqualTo(upOffsetMilliseconds));
            Assert.That(json.GetProperty("DanceKeyPressMilliseconds").GetInt32(), Is.EqualTo(65));
            Assert.That(json.GetProperty("DanceKeyReleaseMilliseconds").GetInt32(), Is.EqualTo(25));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [TestCase(-501, -500)]
    [TestCase(501, 500)]
    [Apartment(ApartmentState.STA)]
    public void Dance_playback_offset_normalizes_loaded_and_edited_values(int value, int expected)
    {
        var root = Path.Combine(TestContext.CurrentContext.TestDirectory, $"dance-settings-{Guid.NewGuid():N}");
        var store = new PortableStore(root);
        try
        {
            store.Write("config/settings.json", new { DancePlaybackOffsetMilliseconds = value });
            using var session = new WorkingSession(store);
            Assert.That(session.DancePlaybackOffsetMilliseconds, Is.EqualTo(expected));
            session.SetDancePlaybackOffsetMilliseconds(-value);
            Assert.That(session.DancePlaybackOffsetMilliseconds, Is.EqualTo(-expected));
            var preview = new PreviewSession();
            Assert.That(preview.DancePlaybackOffsetMilliseconds, Is.Zero);
            preview.SetDancePlaybackOffsetMilliseconds(value);
            Assert.That(preview.DancePlaybackOffsetMilliseconds, Is.EqualTo(expected));
            preview.SetDancePlaybackOffsetMilliseconds(-value);
            Assert.That(preview.DancePlaybackOffsetMilliseconds, Is.EqualTo(-expected));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [TestCase(-1, 10, 5)]
    [TestCase(999, 200, 100)]
    [TestCase(60, 60, 60)]
    [Apartment(ApartmentState.STA)]
    public void Dance_key_timing_normalizes_loaded_and_edited_values(int value, int expectedPress,
        int expectedRelease)
    {
        var root = Path.Combine(TestContext.CurrentContext.TestDirectory, $"dance-settings-{Guid.NewGuid():N}");
        var store = new PortableStore(root);
        try
        {
            store.Write("config/settings.json", new
            {
                DanceKeyPressMilliseconds = value,
                DanceKeyReleaseMilliseconds = value
            });
            using var session = new WorkingSession(store);
            Assert.That(session.DanceKeyPressMilliseconds, Is.EqualTo(expectedPress));
            Assert.That(session.DanceKeyReleaseMilliseconds, Is.EqualTo(expectedRelease));
            session.SetDanceKeyPressMilliseconds(40);
            session.SetDanceKeyReleaseMilliseconds(20);
            session.SetDanceKeyPressMilliseconds(value);
            session.SetDanceKeyReleaseMilliseconds(value);
            Assert.That(session.DanceKeyPressMilliseconds, Is.EqualTo(expectedPress));
            Assert.That(session.DanceKeyReleaseMilliseconds, Is.EqualTo(expectedRelease));
            var preview = new PreviewSession();
            Assert.That(preview.DanceKeyPressMilliseconds, Is.EqualTo(40));
            Assert.That(preview.DanceKeyReleaseMilliseconds, Is.EqualTo(20));
            preview.SetDanceKeyPressMilliseconds(value);
            preview.SetDanceKeyReleaseMilliseconds(value);
            Assert.That(preview.DanceKeyPressMilliseconds, Is.EqualTo(expectedPress));
            Assert.That(preview.DanceKeyReleaseMilliseconds, Is.EqualTo(expectedRelease));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [TestCase(-201, -200)]
    [TestCase(201, 200)]
    [Apartment(ApartmentState.STA)]
    public void Dance_up_offset_normalizes_loaded_and_edited_values(int value, int expected)
    {
        var root = Path.Combine(TestContext.CurrentContext.TestDirectory, $"dance-settings-{Guid.NewGuid():N}");
        var store = new PortableStore(root);
        try
        {
            store.Write("config/settings.json", new { DanceUpOffsetMilliseconds = value });
            using var session = new WorkingSession(store);
            Assert.That(session.DanceUpOffsetMilliseconds, Is.EqualTo(expected));
            session.SetDanceUpOffsetMilliseconds(-value);
            Assert.That(session.DanceUpOffsetMilliseconds, Is.EqualTo(-expected));
            var preview = new PreviewSession();
            Assert.That(preview.DanceUpOffsetMilliseconds, Is.Zero);
            preview.SetDanceUpOffsetMilliseconds(value);
            Assert.That(preview.DanceUpOffsetMilliseconds, Is.EqualTo(expected));
            preview.SetDanceUpOffsetMilliseconds(-value);
            Assert.That(preview.DanceUpOffsetMilliseconds, Is.EqualTo(-expected));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void Dance_settings_tab_binds_controls_and_resets_its_own_appearance()
    {
        var app = System.Windows.Application.Current ?? new XXB.Desktop.App();
        if (app.Resources["GameOverlayPage"] is null)
            ((XXB.Desktop.App)app).InitializeComponent();
        var resources = app.Resources;
        var session = new PreviewSession();
        var viewModel = new WorkbenchViewModel(session);
        try
        {
            var root = new ContentControl
            {
                Resources = resources,
                Content = viewModel,
                ContentTemplate = (System.Windows.DataTemplate)resources["GameOverlayPage"]
            };
            root.Measure(new System.Windows.Size(760, 640));
            root.Arrange(new System.Windows.Rect(0, 0, 760, 640));
            root.UpdateLayout();
            var tabs = FindVisuals<TabControl>(root).Single();
            tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Header, "跳舞"));
            root.UpdateLayout();
            var toggle = FindVisuals<ToggleSwitch>(tabs).Single();
            toggle.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, false);
            Assert.That(session.DanceOverlayEnabled, Is.False);
            var numbers = FindVisuals<IntegerBox>(tabs).ToArray();
            Assert.That(numbers, Has.Length.EqualTo(3), "opacity, size and border width");
            Assert.That(numbers.Any(box => AutomationProperties.GetName(box) == "跳舞按键整体偏移"),
                Is.False, "the playback offset is part of run settings");
            numbers.Single(box => AutomationProperties.GetName(box) == "跳舞浮窗透明度")
                .SetCurrentValue(IntegerBox.ValueProperty, 51);
            Assert.That(session.DanceOverlayAppearance.OpacityPercent, Is.EqualTo(51));
            var colors = FindVisuals<ComboBox>(tabs).ToArray();
            Assert.That(colors, Has.Length.EqualTo(4));
            colors.Single(box => AutomationProperties.GetName(box) == "跳舞浮窗进度颜色")
                .SetCurrentValue(System.Windows.Controls.Primitives.Selector.SelectedValueProperty, "pink");
            Assert.That(session.DanceOverlayAppearance.ProgressColorKey, Is.EqualTo("pink"));
            var runningOptions = session.RunningOverlayAppearance;
            viewModel.ResetDanceOverlayAppearance.Execute(null);
            root.UpdateLayout();
            Assert.That(session.DanceOverlayAppearance, Is.EqualTo(DanceOverlayOptions.Default));
            Assert.That(session.RunningOverlayAppearance, Is.EqualTo(runningOptions));
            Assert.That(numbers.Single(box => AutomationProperties.GetName(box) == "跳舞浮窗透明度").Value,
                Is.EqualTo(DanceOverlayOptions.Default.OpacityPercent));
            Assert.That(toggle.IsChecked, Is.False);
            Assert.That(session.DancePlaybackOffsetMilliseconds, Is.Zero);
        }
        finally
        {
            viewModel.DisposeFloatingOverlay();
        }
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void Dance_playback_offset_binds_from_the_run_page_details()
    {
        var app = System.Windows.Application.Current ?? new XXB.Desktop.App();
        if (app.Resources["RunPage"] is null)
            ((XXB.Desktop.App)app).InitializeComponent();
        var session = new PreviewSession();
        var viewModel = new WorkbenchViewModel(session);
        try
        {
            viewModel.SelectedModule = viewModel.Dance;
            var root = new ContentControl
            {
                Resources = app.Resources,
                Content = viewModel,
                ContentTemplate = (System.Windows.DataTemplate)app.Resources["RunPage"]
            };
            root.Measure(new System.Windows.Size(1000, 720));
            root.Arrange(new System.Windows.Rect(0, 0, 1000, 720));
            root.UpdateLayout();

            var offset = FindVisuals<IntegerBox>(root)
                .Single(box => AutomationProperties.GetName(box) == "跳舞按键整体偏移");
            Assert.That(offset.Minimum, Is.EqualTo(-500));
            Assert.That(offset.Maximum, Is.EqualTo(500));
            offset.Text = "-85";
            Assert.That(session.DancePlaybackOffsetMilliseconds, Is.EqualTo(-85));
            offset.Text = "120";
            Assert.That(session.DancePlaybackOffsetMilliseconds, Is.EqualTo(120));
            var upOffset = FindVisuals<IntegerBox>(root)
                .Single(box => AutomationProperties.GetName(box) == "跳舞上方向微调");
            Assert.That(upOffset.Minimum, Is.EqualTo(-200));
            Assert.That(upOffset.Maximum, Is.EqualTo(200));
            upOffset.Text = "-30";
            Assert.That(session.DanceUpOffsetMilliseconds, Is.EqualTo(-30));
            upOffset.Text = "25";
            Assert.That(session.DanceUpOffsetMilliseconds, Is.EqualTo(25));
            viewModel.ResetDanceOverlayAppearance.Execute(null);
            Assert.That(session.DancePlaybackOffsetMilliseconds, Is.EqualTo(120));
            Assert.That(session.DanceUpOffsetMilliseconds, Is.EqualTo(25));
            session.SetDanceUpOffsetMilliseconds(-20);
            Assert.That(upOffset.Value, Is.EqualTo(-20));

            var press = FindVisuals<IntegerBox>(root)
                .Single(box => AutomationProperties.GetName(box) == "跳舞按键按住时长");
            var release = FindVisuals<IntegerBox>(root)
                .Single(box => AutomationProperties.GetName(box) == "跳舞同方向松开间隔");
            Assert.That(press.Minimum, Is.EqualTo(10));
            Assert.That(press.Maximum, Is.EqualTo(200));
            Assert.That(release.Minimum, Is.EqualTo(5));
            Assert.That(release.Maximum, Is.EqualTo(100));
            press.Text = "55";
            release.Text = "30";
            Assert.That(session.DanceKeyPressMilliseconds, Is.EqualTo(55));
            Assert.That(session.DanceKeyReleaseMilliseconds, Is.EqualTo(30));
            viewModel.ResetDanceOverlayAppearance.Execute(null);
            Assert.That(session.DanceKeyPressMilliseconds, Is.EqualTo(55));
            Assert.That(session.DanceKeyReleaseMilliseconds, Is.EqualTo(30));
            session.SetDanceKeyPressMilliseconds(75);
            session.SetDanceKeyReleaseMilliseconds(35);
            Assert.That(press.Value, Is.EqualTo(75));
            Assert.That(release.Value, Is.EqualTo(35));

            var text = FindVisuals<TextBlock>(root).Select(block => block.Text).ToArray();
            Assert.That(text, Does.Not.Contain("声音按键映射"));
            Assert.That(text, Does.Not.Contain("上 → W"));
            Assert.That(text, Does.Not.Contain("左 → A"));
            Assert.That(text, Does.Not.Contain("右 → D"));

            session.SetSafeMode(false);
            session.SetModuleRunning(ModuleId.Dance, true);
            Assert.That(viewModel.Dance.Phase, Is.EqualTo("准备预演"));
        }
        finally
        {
            viewModel.DisposeFloatingOverlay();
        }
    }

    private static IEnumerable<T> FindVisuals<T>(System.Windows.DependencyObject root)
        where T : System.Windows.DependencyObject
    {
        if (root is T item)
            yield return item;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in FindVisuals<T>(VisualTreeHelper.GetChild(root, index)))
                yield return child;
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void Timeline_window_uses_no_activate_tool_styles_and_clears_hidden_content()
    {
        var window = new DanceTimelineOverlayWindow();
        try
        {
            Assert.That(window.ShowActivated, Is.False);
            Assert.That(window.ShowInTaskbar, Is.False);
            Assert.That(window.Focusable, Is.False);
            var handle = new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
            var style = (long)GetWindowLongPtr(handle, -20);
            Assert.That(style & 0x08000080, Is.EqualTo(0x08000080));
            Assert.That(SendMessage(handle, 0x21, 0, 0), Is.EqualTo((nint)3));
            Assert.That(window.IsVisible, Is.False, "creating the handle keeps the window hidden");
            window.Snapshot = new(Milliseconds(3000), 0, true, []);
            window.HideTimeline();
            Assert.That(window.Snapshot, Is.Null);
            window.Snapshot = new(Milliseconds(3000), 0, true, []);
            window.ShowFor(new(1, 1, 1, ReadOnlyMemory<byte>.Empty), window.Snapshot);
            Assert.That(window.IsVisible, Is.False);
            Assert.That(window.Snapshot, Is.Null, "an invalid game target clears stale content");
        }
        finally
        {
            window.Close();
        }
    }

    [Test]
    public void Recording_uses_one_start_cue_and_excludes_the_formal_audio()
    {
        var sequence = new DanceSequence();
        Assert.That(sequence.BeginPlayback(Milliseconds(1000)), Is.False);
        sequence.BeginRecording(Milliseconds(2000));
        Assert.That(sequence.Record(new(DanceDirection.Left, Milliseconds(2150), .9)), Is.True);
        Assert.That(sequence.Record(new(DanceDirection.Up, Milliseconds(1990), .9)), Is.False);
        Assert.That(sequence.BeginPlayback(Milliseconds(3000)), Is.True);
        Assert.That(sequence.BeginPlayback(Milliseconds(3050)), Is.False);
        Assert.That(sequence.Record(new(DanceDirection.Right, Milliseconds(2900), .9)), Is.True,
            "a late recognition result is retained by the original cue timestamp");
        Assert.That(sequence.Record(new(DanceDirection.Up, Milliseconds(3010), .9)), Is.False);
        var notes = sequence.GetPlaybackNotes(out var complete);
        Assert.That(notes, Has.Count.EqualTo(2));
        Assert.That(notes[0].OffsetTicks, Is.EqualTo(Milliseconds(150)));
        Assert.That(complete, Is.False);
        sequence.AdvanceAudio(Milliseconds(3000));
        Assert.That(sequence.IsComplete, Is.True);
        sequence.BeginRecording(Milliseconds(4000));
        Assert.That(sequence.Count, Is.Zero);
        Assert.That(notes, Has.Count.EqualTo(2), "a previously read playback snapshot remains immutable");
    }

    [Test]
    public void Persistent_images_and_short_detection_dropouts_do_not_repeat_transitions()
    {
        var latch = new DanceCueLatch();
        Assert.That(latch.Observe(DanceCue.Remember, Milliseconds(100)), Is.EqualTo(DanceCue.Remember));
        Assert.That(latch.Observe(DanceCue.Remember, Milliseconds(150)), Is.EqualTo(DanceCue.None));
        latch.Observe(DanceCue.None, Milliseconds(170));
        Assert.That(latch.Observe(DanceCue.Remember, Milliseconds(200)), Is.EqualTo(DanceCue.None));
        Assert.That(latch.Observe(DanceCue.Start, Milliseconds(250)), Is.EqualTo(DanceCue.Start));
        Assert.That(latch.Observe(DanceCue.Start, Milliseconds(300)), Is.EqualTo(DanceCue.None));
        latch.Observe(DanceCue.None, Milliseconds(350));
        latch.Observe(DanceCue.None, Milliseconds(550));
        Assert.That(latch.Observe(DanceCue.Remember, Milliseconds(600)), Is.EqualTo(DanceCue.Remember));
    }

    [TestCase("dance_remember.png", DanceCue.Remember)]
    [TestCase("dance_start.png", DanceCue.Start)]
    public void Images_match_inside_the_fixed_region_only(string fileName, object expectedCue)
    {
        var directory = Path.Combine(TestContext.CurrentContext.TestDirectory, "assets", "templates");
        using var template = Cv2.ImRead(Path.Combine(directory, fileName));
        using var vision = new DanceVision(directory);
        Assert.That(DanceVision.SearchRegion, Is.EqualTo(new WindowRegion(890, 280, 100, 90)));
        Assert.That(vision.Observe(CreateFrame(template, 900, 290)), Is.EqualTo(expectedCue));
        Assert.That(vision.Observe(CreateFrame(template, 850, 280)), Is.EqualTo(DanceCue.None));
        Assert.That(vision.Observe(CreateFrame(template, 300, 280)), Is.EqualTo(DanceCue.None));
    }

    [Test]
    public void Known_left_left_right_clip_keeps_order_and_audio_start_timestamps()
    {
        var path = Path.Combine(TestContext.CurrentContext.TestDirectory,
            "TestAssets", "dance-left-left-right.wav");
        var samples = ReadSamples(File.ReadAllBytes(path));
        var matches = new List<DanceAudioMatch>();
        var recognizer = new DanceAudioRecognizer((DanceAudioMatch match) => matches.Add(match));
        const int packetFrames = 480;
        var origin = Milliseconds(10000);
        for (var index = 0; index < samples.Length; index += packetFrames * 2)
        {
            var length = Math.Min(packetFrames * 2, samples.Length - index);
            recognizer.Process(samples.AsSpan(index, length).ToArray(),
                origin + Milliseconds(index / 2d / 48));
        }
        recognizer.AdvanceSilence(origin + Milliseconds(samples.Length / 2d / 48 + 500));
        TestContext.Out.WriteLine(string.Join(", ", matches.Select(match =>
            $"{match.Direction}@{(match.Timestamp - origin) * 1000d / Stopwatch.Frequency:F2}ms/{match.Score:F3}")));
        Assert.That(matches.Select(match => match.Direction),
            Is.EqualTo(new[] { DanceDirection.Left, DanceDirection.Left, DanceDirection.Right }));
        Assert.That(matches.Select(match => match.Timestamp).Zip(
                matches.Skip(1).Select(match => match.Timestamp), (first, next) => next > first).All(value => value),
            Is.True, "the recorded cue start times should preserve the detected order");
        var offsets = matches.Select(match => (match.Timestamp - origin) * 1000d /
            Stopwatch.Frequency).ToArray();
        Assert.That(offsets[0], Is.EqualTo(80).Within(15));
        Assert.That(offsets[1], Is.EqualTo(346.67).Within(15));
        Assert.That(offsets[2], Is.EqualTo(1064).Within(15));
    }

    [TestCase(240)]
    [TestCase(480)]
    [TestCase(1024)]
    public void Real_device_recordings_preserve_directions_and_audio_intervals(int packetFrames)
    {
        // Expected anchors come from full original recordings, independently of the cropped templates.
        var cases = new[]
        {
            (FileName: "dance-real-right-up-left.wav",
                Expected: new[] { DanceDirection.Right, DanceDirection.Up, DanceDirection.Left },
                Starts: new[] { 329.042, 1016.042, 1275.708 }),
            (FileName: "dance-real-left-left-left.wav",
                Expected: new[] { DanceDirection.Left, DanceDirection.Left, DanceDirection.Left },
                Starts: new[] { 537.042, 889.042, 1251.708 }),
            (FileName: "dance-real-right-up-up.wav",
                Expected: new[] { DanceDirection.Right, DanceDirection.Up, DanceDirection.Up },
                Starts: new[] { 569.708, 1480.708, 1854.042 })
        };

        foreach (var testCase in cases)
        {
            var path = Path.Combine(TestContext.CurrentContext.TestDirectory,
                "TestAssets", testCase.FileName);
            var samples = ReadSamples(File.ReadAllBytes(path));
            var matches = new List<DanceAudioMatch>();
            var recognizer = new DanceAudioRecognizer((DanceAudioMatch match) => matches.Add(match));
            var origin = Milliseconds(10000);
            for (var index = 0; index < samples.Length; index += packetFrames * 2)
            {
                var length = Math.Min(packetFrames * 2, samples.Length - index);
                recognizer.Process(samples.AsSpan(index, length).ToArray(),
                    origin + Milliseconds(index / 2d / 48));
            }

            recognizer.AdvanceSilence(origin + Milliseconds(samples.Length / 2d / 48 + 700));
            TestContext.Out.WriteLine($"{testCase.FileName}: " + string.Join(", ",
                matches.Select(match =>
                    $"{match.Direction}@{(match.Timestamp - origin) * 1000d / Stopwatch.Frequency:F1}ms/{match.Score:F3}")));
            Assert.That(matches.Select(match => match.Direction), Is.EqualTo(testCase.Expected),
                testCase.FileName);
            for (var index = 0; index < matches.Count; index++)
            {
                var offset = (matches[index].Timestamp - origin) * 1000d / Stopwatch.Frequency;
                Assert.That(offset, Is.EqualTo(testCase.Starts[index]).Within(1), testCase.FileName);
                if (index > 0)
                {
                    var interval = (matches[index].Timestamp - matches[index - 1].Timestamp) *
                                   1000d / Stopwatch.Frequency;
                    Assert.That(interval,
                        Is.EqualTo(testCase.Starts[index] - testCase.Starts[index - 1]).Within(1),
                        testCase.FileName);
                }
            }
        }
    }

    [TestCase(240)]
    [TestCase(480)]
    [TestCase(1024)]
    public void Noisy_recordings_recover_verified_weak_cues_without_duplicate_peaks(int packetFrames)
    {
        // These anchors retain existing detections and the three inspected weak candidates.
        var cases = new[]
        {
            (FileName: "dance-noisy-1.wav",
                Expected: new[]
                {
                    DanceDirection.Right, DanceDirection.Up, DanceDirection.Up, DanceDirection.Left,
                    DanceDirection.Right, DanceDirection.Right, DanceDirection.Up, DanceDirection.Up,
                    DanceDirection.Right, DanceDirection.Right, DanceDirection.Up, DanceDirection.Up,
                    DanceDirection.Left, DanceDirection.Left, DanceDirection.Up, DanceDirection.Up,
                    DanceDirection.Right, DanceDirection.Up, DanceDirection.Left
                },
                Starts: new[]
                {
                    173.750, 1095.333, 1641.667, 2264.000, 3117.667, 3491.000,
                    4060.667, 4975.583, 5141.917, 5504.583, 6728.417, 7091.083,
                    7361.417, 8284.917, 8761.250, 9113.250, 9827.417, 10738.417, 10998.083
                }),
            (FileName: "dance-noisy-2.wav",
                Expected: new[]
                {
                    DanceDirection.Right, DanceDirection.Left, DanceDirection.Left, DanceDirection.Right,
                    DanceDirection.Left, DanceDirection.Up, DanceDirection.Left, DanceDirection.Up,
                    DanceDirection.Left, DanceDirection.Right, DanceDirection.Right, DanceDirection.Up,
                    DanceDirection.Left, DanceDirection.Left
                },
                Starts: new[]
                {
                    277.417, 733.417, 1106.750, 1248.083, 1967.000, 2422.000, 2681.667,
                    3030.000, 3873.250, 4505.250, 4750.583, 5981.167, 6592.833, 6827.500
                })
        };

        foreach (var testCase in cases)
        {
            var path = Path.Combine(TestContext.CurrentContext.TestDirectory, "TestAssets", testCase.FileName);
            var samples = ReadSamples(File.ReadAllBytes(path));
            var matches = RecognizeRecording(samples, packetFrames);
            TestContext.Out.WriteLine($"{testCase.FileName}: " + string.Join(", ", matches.Select(match =>
                $"{match.Direction}@{match.Timestamp * 1000d / Stopwatch.Frequency:F3}ms/{match.Score:F3}")));
            Assert.That(matches.Select(match => match.Direction), Is.EqualTo(testCase.Expected), testCase.FileName);
            for (var index = 0; index < matches.Count; index++)
                Assert.That(matches[index].Timestamp * 1000d / Stopwatch.Frequency,
                    Is.EqualTo(testCase.Starts[index]).Within(1), testCase.FileName);
        }
    }

    [Test]
    public void Background_only_sections_do_not_create_directions()
    {
        var path = Path.Combine(TestContext.CurrentContext.TestDirectory, "TestAssets", "dance-noisy-1.wav");
        var samples = ReadSamples(File.ReadAllBytes(path));
        var background = samples.AsSpan(2600 * 96, 500 * 96).ToArray();
        Assert.That(RecognizeRecording(background, 480), Is.Empty);
    }

    [TestCase("Up")]
    [TestCase("Left")]
    [TestCase("Right")]
    public void Closely_spaced_repeated_cues_remain_distinct(string directionName)
    {
        var template = ReadTemplate(directionName);
        var samples = new short[48000 * 2];
        foreach (var insertionMilliseconds in new[] { 200, 300 })
        {
            var offset = insertionMilliseconds * 96;
            for (var index = 0; index < template.Length; index++)
                samples[offset + index] += (short)(template[index] / 2);
        }
        var matches = RecognizeRecording(samples, 480);
        Assert.That(matches.Select(match => match.Direction),
            Is.EqualTo(new[] { Enum.Parse<DanceDirection>(directionName), Enum.Parse<DanceDirection>(directionName) }));
        Assert.That((matches[1].Timestamp - matches[0].Timestamp) * 1000d / Stopwatch.Frequency,
            Is.EqualTo(100).Within(1));
    }

    [TestCase("Up", 0)]
    [TestCase("Left", 40)]
    [TestCase("Right", 60)]
    public void Exact_template_timestamp_tracks_the_known_audio_insertion_position(
        string directionName, int cropMilliseconds)
    {
        var direction = Enum.Parse<DanceDirection>(directionName);
        var template = ReadTemplate(directionName);
        var insertionFrames = (200 + cropMilliseconds) * 48;
        var samples = new short[(insertionFrames + template.Length / 2 + 9600) * 2];
        template.CopyTo(samples, insertionFrames * 2);
        var matches = new List<DanceAudioMatch>();
        var recognizer = new DanceAudioRecognizer((DanceAudioMatch match) => matches.Add(match));
        const int packetFrames = 480;
        var origin = Milliseconds(10000);
        for (var index = 0; index < samples.Length; index += packetFrames * 2)
        {
            var length = Math.Min(packetFrames * 2, samples.Length - index);
            recognizer.Process(samples.AsSpan(index, length).ToArray(),
                origin + Milliseconds(index / 2d / 48));
        }
        recognizer.AdvanceSilence(origin + Milliseconds(samples.Length / 2d / 48 + 500));
        Assert.That(matches, Has.Count.EqualTo(1));
        Assert.That(matches[0].Direction, Is.EqualTo(direction));
        var detectedAt = (matches[0].Timestamp - origin) * 1000d / Stopwatch.Frequency;
        TestContext.Out.WriteLine($"synthetic {direction} at {detectedAt:F2}ms score={matches[0].Score:F3}");
        Assert.That(detectedAt, Is.EqualTo(200).Within(1));
    }

    [Test]
    public void Overlapping_directions_are_ordered_by_corrected_onsets()
    {
        var samples = new short[48000 * 2];
        AddTemplate("Right", 260);
        AddTemplate("Up", 220);
        var matches = new List<DanceAudioMatch>();
        var recognizer = new DanceAudioRecognizer((DanceAudioMatch match) => matches.Add(match));
        var origin = Milliseconds(10000);
        for (var index = 0; index < samples.Length; index += 960)
            recognizer.Process(samples.AsSpan(index, 960).ToArray(), origin + Milliseconds(index / 96d));
        recognizer.AdvanceSilence(origin + Milliseconds(1500));
        TestContext.Out.WriteLine(string.Join(", ", matches.Select(match =>
            $"{match.Direction}@{(match.Timestamp - origin) * 1000d / Stopwatch.Frequency:F2}ms/{match.Score:F3}")));
        Assert.That(matches.Select(match => match.Direction),
            Is.EqualTo(new[] { DanceDirection.Right, DanceDirection.Up }));
        Assert.That(matches[0].Timestamp, Is.EqualTo(origin + Milliseconds(200)).Within(Milliseconds(1)));
        Assert.That(matches[1].Timestamp, Is.EqualTo(origin + Milliseconds(220)).Within(Milliseconds(1)));

        void AddTemplate(string name, int insertionMilliseconds)
        {
            var template = ReadTemplate(name);
            var offset = insertionMilliseconds * 48 * 2;
            for (var index = 0; index < template.Length; index++)
                samples[offset + index] += (short)(template[index] / 2);
        }
    }

    [Test]
    public void Silence_completes_an_empty_preview()
    {
        var recognizer = new DanceAudioRecognizer((DanceAudioMatch _) => Assert.Fail("unexpected cue"));
        var sequence = new DanceSequence();
        sequence.BeginRecording(Milliseconds(1000));
        sequence.BeginPlayback(Milliseconds(2000));
        recognizer.AdvanceSilence(Milliseconds(2500));
        sequence.AdvanceAudio(recognizer.AnalyzedThroughTimestamp);
        Assert.That(sequence.IsComplete, Is.True);
    }

    [Test]
    public void Silence_flushes_the_tail_once_and_recognition_resumes_after_the_gap()
    {
        var matches = new List<DanceAudioMatch>();
        var recognizer = new DanceAudioRecognizer((DanceAudioMatch match) => matches.Add(match));
        var origin = Milliseconds(10000);
        var up = ReadTemplate("Up");
        Feed(up, origin);
        var packetEnd = origin + Milliseconds(up.Length / 96d);
        recognizer.AdvanceSilence(packetEnd + Milliseconds(340));
        Assert.That(matches.Select(match => match.Direction), Is.EqualTo(new[] { DanceDirection.Up }));
        var watermark = recognizer.AnalyzedThroughTimestamp;
        recognizer.AdvanceSilence(packetEnd + Milliseconds(350));
        Assert.That(recognizer.AnalyzedThroughTimestamp, Is.GreaterThan(watermark));
        for (var elapsed = 400; elapsed <= 1500; elapsed += 100)
            recognizer.AdvanceSilence(packetEnd + Milliseconds(elapsed));
        Assert.That(matches, Has.Count.EqualTo(1));

        var left = ReadTemplate("Left");
        Feed(left, origin + Milliseconds(2040));
        recognizer.AdvanceSilence(origin + Milliseconds(3000));
        Assert.That(matches.Select(match => match.Direction),
            Is.EqualTo(new[] { DanceDirection.Up, DanceDirection.Left }));
        Assert.That(matches[1].Timestamp, Is.EqualTo(origin + Milliseconds(2000)).Within(Milliseconds(1)));

        void Feed(short[] samples, long timestamp)
        {
            for (var index = 0; index < samples.Length; index += 960)
            {
                var length = Math.Min(960, samples.Length - index);
                recognizer.Process(samples.AsSpan(index, length).ToArray(),
                    timestamp + Milliseconds(index / 96d));
            }
        }
    }

    [TestCase(30)]
    [TestCase(100)]
    [TestCase(600)]
    public void Packet_gaps_preserve_the_cue_before_process_audio_resumes(int gapMilliseconds)
    {
        var matches = new List<DanceAudioMatch>();
        var recognizer = new DanceAudioRecognizer((DanceAudioMatch match) => matches.Add(match));
        var origin = Milliseconds(10000);
        var up = ReadTemplate("Up");
        var left = ReadTemplate("Left");
        var secondPacketAt = origin + Milliseconds(up.Length / 96d + gapMilliseconds);
        Feed(up, origin);
        Feed(left, secondPacketAt);
        recognizer.AdvanceSilence(secondPacketAt + Milliseconds(left.Length / 96d + 500));
        Assert.That(matches.Select(match => match.Direction),
            Is.EqualTo(new[] { DanceDirection.Up, DanceDirection.Left }));
        Assert.That(matches[0].Timestamp, Is.EqualTo(origin).Within(Milliseconds(1)));
        Assert.That(matches[1].Timestamp,
            Is.EqualTo(secondPacketAt - Milliseconds(40)).Within(Milliseconds(1)));

        void Feed(short[] samples, long timestamp)
        {
            for (var index = 0; index < samples.Length; index += 960)
            {
                var length = Math.Min(960, samples.Length - index);
                recognizer.Process(samples.AsSpan(index, length).ToArray(),
                    timestamp + Milliseconds(index / 96d));
            }
        }
    }

    [TestCase(50)]
    [TestCase(100)]
    [TestCase(250)]
    [NonParallelizable]
    public async Task Playback_preserves_equal_intervals_on_a_dedicated_thread(int intervalMilliseconds)
    {
        const int count = 24;
        var sequence = new DanceSequence();
        var recordingStart = Stopwatch.GetTimestamp() - Stopwatch.Frequency * 20;
        sequence.BeginRecording(recordingStart);
        for (var index = 0; index < count; index++)
            sequence.Record(new((DanceDirection)(index % 3),
                recordingStart + Milliseconds(200 + index * intervalMilliseconds), .9));
        var start = Stopwatch.GetTimestamp();
        sequence.BeginPlayback(start);
        sequence.AdvanceAudio(start);
        var presses = new List<double>();
        var threadIds = new HashSet<int>();
        var usedThreadPool = false;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await WorkingSession.ReplayDanceAsync(sequence, (_, up) =>
        {
            threadIds.Add(Environment.CurrentManagedThreadId);
            usedThreadPool |= Thread.CurrentThread.IsThreadPoolThread;
            if (!up)
                presses.Add((Stopwatch.GetTimestamp() - start) * 1000d / Stopwatch.Frequency);
        }, cancellation.Token);

        Assert.That(presses.Count, Is.EqualTo(count));
        Assert.That(threadIds.Count, Is.EqualTo(1));
        Assert.That(usedThreadPool, Is.False);
        var errors = presses.Select((at, index) => at - 200 - index * intervalMilliseconds).ToArray();
        var intervals = presses.Zip(presses.Skip(1), (first, next) => next - first).ToArray();
        TestContext.Out.WriteLine(
            $"spacing={intervalMilliseconds}ms, max lateness={errors.Max():F3}ms, " +
            $"actual intervals={intervals.Min():F3}..{intervals.Max():F3}ms");
        Assert.That(errors, Is.All.GreaterThanOrEqualTo(0).And.LessThan(8));
        Assert.That(intervals, Is.All.EqualTo(intervalMilliseconds).Within(8));
    }

    [Test]
    public async Task Playback_cancellation_interrupts_a_distant_timer_deadline()
    {
        var sequence = new DanceSequence();
        var origin = Stopwatch.GetTimestamp() - Stopwatch.Frequency * 20;
        sequence.BeginRecording(origin);
        sequence.Record(new(DanceDirection.Up, origin + Milliseconds(10), .9));
        sequence.Record(new(DanceDirection.Left, origin + Milliseconds(10_000), .9));
        var start = Stopwatch.GetTimestamp();
        sequence.BeginPlayback(start);
        sequence.AdvanceAudio(start);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new List<(DanceDirection Direction, bool Up)>();
        var playback = WorkingSession.ReplayDanceAsync(sequence, (direction, up) =>
        {
            events.Add((direction, up));
            if (up)
                released.TrySetResult();
        }, cancellation.Token);
        await released.Task.WaitAsync(cancellation.Token);
        await Task.Delay(20, cancellation.Token);
        cancellation.Cancel();
        try
        {
            await playback.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Fail("Playback should be canceled while the next note is still far away.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        Assert.That(events, Is.EqualTo(new[]
        {
            (DanceDirection.Up, false), (DanceDirection.Up, true)
        }));
    }

    [TestCase(-60)]
    [TestCase(0)]
    [TestCase(110)]
    public async Task Playback_shifts_all_close_notes_and_releases_repeated_keys(int playbackOffsetMilliseconds)
    {
        var sequence = new DanceSequence();
        var origin = Stopwatch.GetTimestamp() - Milliseconds(2000);
        sequence.BeginRecording(origin);
        sequence.Record(new(DanceDirection.Left, origin + Milliseconds(100), .9));
        sequence.Record(new(DanceDirection.Right, origin + Milliseconds(130), .9));
        sequence.Record(new(DanceDirection.Right, origin + Milliseconds(160), .9));
        var playbackStart = Stopwatch.GetTimestamp();
        sequence.BeginPlayback(playbackStart);
        sequence.AdvanceAudio(playbackStart);
        var events = new List<(DanceDirection Direction, bool Up, long Timestamp)>();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await WorkingSession.ReplayDanceAsync(sequence,
            (direction, up) => events.Add((direction, up, Stopwatch.GetTimestamp())), cancellation.Token,
            playbackOffsetMilliseconds);
        var presses = events.Where(item => !item.Up).ToArray();
        Assert.That(presses.Select(item => item.Direction),
            Is.EqualTo(new[] { DanceDirection.Left, DanceDirection.Right, DanceDirection.Right }));
        for (var index = 0; index < presses.Length; index++)
        {
            var elapsed = (presses[index].Timestamp - playbackStart) * 1000d / Stopwatch.Frequency;
            TestContext.Out.WriteLine($"press {index} at {elapsed:F2}ms");
            Assert.That(elapsed, Is.EqualTo(100 + index * 30 + playbackOffsetMilliseconds).Within(35));
        }
        Assert.That(events.Count(item => item.Up), Is.EqualTo(3));
        var firstRightRelease = events.FindIndex(item => item.Direction == DanceDirection.Right && item.Up);
        var secondRightPress = events.FindLastIndex(item => item.Direction == DanceDirection.Right && !item.Up);
        Assert.That(firstRightRelease, Is.LessThan(secondRightPress));
        Assert.That((events[^1].Timestamp - presses[^1].Timestamp) * 1000d / Stopwatch.Frequency,
            Is.EqualTo(40).Within(15), "the offset preserves the final key's hold duration");
    }

    [TestCase(40, 20, 70)]
    [TestCase(10, 20, 100)]
    [TestCase(120, 20, 50)]
    [TestCase(120, 40, 30)]
    [TestCase(200, 100, 20)]
    [NonParallelizable]
    public async Task Repeated_notes_shorten_holds_and_preserve_the_original_press_times(
        int holdMilliseconds, int gapMilliseconds, int intervalMilliseconds)
    {
        const int count = 8;
        var sequence = new DanceSequence();
        var origin = Stopwatch.GetTimestamp() - Milliseconds(2000);
        sequence.BeginRecording(origin);
        for (var index = 0; index < count; index++)
            sequence.Record(new(DanceDirection.Left,
                origin + Milliseconds(200 + index * intervalMilliseconds), .9));
        var start = Stopwatch.GetTimestamp();
        sequence.BeginPlayback(start);
        sequence.AdvanceAudio(start);
        var events = new List<(bool Up, double At)>();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await WorkingSession.ReplayDanceAsync(sequence, (_, up) =>
            events.Add((up, (Stopwatch.GetTimestamp() - start) * 1000d / Stopwatch.Frequency)),
            cancellation.Token, keyPressMilliseconds: holdMilliseconds,
            keyReleaseMilliseconds: gapMilliseconds);

        Assert.That(events.Select(item => item.Up),
            Is.EqualTo(Enumerable.Range(0, count * 2).Select(index => index % 2 == 1)));
        var presses = events.Where(item => !item.Up).Select(item => item.At).ToArray();
        var releases = events.Where(item => item.Up).Select(item => item.At).ToArray();
        var reservedGap = Math.Min(gapMilliseconds, intervalMilliseconds / 2d);
        var expectedHold = Math.Min(holdMilliseconds, intervalMilliseconds - reservedGap);
        var expectedGap = intervalMilliseconds - expectedHold;
        var intervals = presses.Zip(presses.Skip(1), (first, next) => next - first).ToArray();
        var gaps = releases.Take(count - 1).Zip(presses.Skip(1), (up, down) => down - up).ToArray();
        TestContext.Out.WriteLine(
            $"hold={holdMilliseconds}ms, gap={gapMilliseconds}ms, spacing={intervalMilliseconds}ms, " +
            $"actual intervals={intervals.Min():F3}..{intervals.Max():F3}ms, " +
            $"actual gaps={gaps.Min():F3}..{gaps.Max():F3}ms");
        for (var index = 0; index < count; index++)
        {
            Assert.That(presses[index], Is.EqualTo(200 + index * intervalMilliseconds).Within(10));
            Assert.That(releases[index] - presses[index],
                Is.EqualTo(index == count - 1 ? holdMilliseconds : expectedHold).Within(8));
        }
        Assert.That(gaps, Is.All.EqualTo(expectedGap).Within(8));
        Assert.That(gaps, Is.All.GreaterThan(expectedGap - 2));
    }

    [TestCase(-100, 20)]
    [TestCase(100, -20)]
    [NonParallelizable]
    public async Task Up_adjustment_preserves_other_directions_and_matches_the_timeline(
        int upOffsetMilliseconds, int playbackOffsetMilliseconds)
    {
        var sequence = new DanceSequence();
        var origin = Stopwatch.GetTimestamp() - Milliseconds(2000);
        sequence.BeginRecording(origin);
        var notes = new[]
        {
            new DanceNote(DanceDirection.Right, Milliseconds(200)),
            new DanceNote(DanceDirection.Up, Milliseconds(260)),
            new DanceNote(DanceDirection.Left, Milliseconds(320)),
            new DanceNote(DanceDirection.Up, Milliseconds(460)),
            new DanceNote(DanceDirection.Right, Milliseconds(520))
        };
        foreach (var note in notes)
            sequence.Record(new(note.Direction, origin + note.OffsetTicks, .9));
        var start = Stopwatch.GetTimestamp();
        sequence.BeginPlayback(start);
        sequence.AdvanceAudio(start);
        var presses = new List<(DanceDirection Direction, long At)>();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await WorkingSession.ReplayDanceAsync(sequence, (direction, up) =>
        {
            if (!up)
                presses.Add((direction, Stopwatch.GetTimestamp() - start));
        }, cancellation.Token, playbackOffsetMilliseconds, upOffsetMilliseconds: upOffsetMilliseconds);

        var expected = notes.Select(note => note with
        {
            OffsetTicks = note.OffsetTicks + Milliseconds(playbackOffsetMilliseconds +
                (note.Direction == DanceDirection.Up ? upOffsetMilliseconds : 0))
        }).OrderBy(note => note.OffsetTicks).ToArray();
        var timeline = sequence.GetTimelineSnapshot(Stopwatch.GetTimestamp())!;
        Assert.That(timeline.Notes, Is.EqualTo(expected));
        Assert.That(presses.Select(press => press.Direction),
            Is.EqualTo(expected.Select(note => note.Direction)));
        for (var index = 0; index < expected.Length; index++)
            Assert.That(presses[index].At, Is.EqualTo(expected[index].OffsetTicks).Within(Milliseconds(10)));
        var rightPresses = presses.Where(press => press.Direction == DanceDirection.Right).ToArray();
        Assert.That(rightPresses[1].At - rightPresses[0].At,
            Is.EqualTo(Milliseconds(320)).Within(Milliseconds(10)));
    }

    [Test]
    public async Task Late_adjusted_notes_do_not_repeat_previously_played_keys()
    {
        var sequence = new DanceSequence();
        var origin = Stopwatch.GetTimestamp() - Milliseconds(2000);
        sequence.BeginRecording(origin);
        sequence.Record(new(DanceDirection.Right, origin + Milliseconds(200), .9));
        sequence.Record(new(DanceDirection.Left, origin + Milliseconds(450), .9));
        var start = Stopwatch.GetTimestamp();
        sequence.BeginPlayback(start);
        var firstPress = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var presses = new List<DanceDirection>();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var playback = WorkingSession.ReplayDanceAsync(sequence, (direction, up) =>
        {
            if (!up)
            {
                presses.Add(direction);
                firstPress.TrySetResult();
            }
        }, cancellation.Token, upOffsetMilliseconds: -100);
        await firstPress.Task.WaitAsync(cancellation.Token);
        sequence.Record(new(DanceDirection.Up, origin + Milliseconds(220), .9));
        sequence.AdvanceAudio(start);
        await playback;
        Assert.That(presses, Is.EqualTo(new[]
        {
            DanceDirection.Right, DanceDirection.Up, DanceDirection.Left
        }));
    }

    [Test]
    public async Task Repeated_direction_release_looks_past_intervening_directions()
    {
        var directions = new[]
        {
            DanceDirection.Left, DanceDirection.Right, DanceDirection.Left,
            DanceDirection.Up, DanceDirection.Left
        };
        var offsets = new[] { 200, 220, 250, 275, 300 };
        var sequence = new DanceSequence();
        var origin = Stopwatch.GetTimestamp() - Milliseconds(2000);
        sequence.BeginRecording(origin);
        for (var index = 0; index < offsets.Length; index++)
            sequence.Record(new(directions[index], origin + Milliseconds(offsets[index]), .9));
        var start = Stopwatch.GetTimestamp();
        sequence.BeginPlayback(start);
        sequence.AdvanceAudio(start);
        var events = new List<(DanceDirection Direction, bool Up, double At)>();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await WorkingSession.ReplayDanceAsync(sequence, (direction, up) =>
            events.Add((direction, up, (Stopwatch.GetTimestamp() - start) * 1000d / Stopwatch.Frequency)),
            cancellation.Token, keyPressMilliseconds: 120, keyReleaseMilliseconds: 20);

        var presses = events.Where(item => !item.Up).ToArray();
        Assert.That(presses.Select(item => item.Direction), Is.EqualTo(directions));
        for (var index = 0; index < offsets.Length; index++)
            Assert.That(presses[index].At, Is.EqualTo(offsets[index]).Within(10));
        var leftReleases = events.Where(item => item.Direction == DanceDirection.Left && item.Up).ToArray();
        Assert.That(leftReleases.Select(item => item.At), Is.EqualTo(new[] { 230, 280, 420 }).Within(10));
        Assert.That(events.Single(item => item.Direction == DanceDirection.Right && item.Up).At,
            Is.EqualTo(340).Within(10));
        Assert.That(events.Single(item => item.Direction == DanceDirection.Up && item.Up).At,
            Is.EqualTo(395).Within(10));
    }

    [Test]
    public async Task Delayed_repeated_note_updates_the_current_release_deadline()
    {
        var sequence = new DanceSequence();
        var origin = Stopwatch.GetTimestamp() - Milliseconds(2000);
        sequence.BeginRecording(origin);
        sequence.Record(new(DanceDirection.Left, origin + Milliseconds(200), .9));
        var start = Stopwatch.GetTimestamp();
        sequence.BeginPlayback(start);
        var pressed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new List<(bool Up, double At)>();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var playback = WorkingSession.ReplayDanceAsync(sequence, (_, up) =>
        {
            events.Add((up, (Stopwatch.GetTimestamp() - start) * 1000d / Stopwatch.Frequency));
            if (!up)
                pressed.TrySetResult();
        }, cancellation.Token, keyPressMilliseconds: 200, keyReleaseMilliseconds: 20);
        await pressed.Task.WaitAsync(cancellation.Token);
        sequence.Record(new(DanceDirection.Left, origin + Milliseconds(260), .9));
        sequence.AdvanceAudio(start);
        await playback;

        Assert.That(events.Select(item => item.Up), Is.EqualTo(new[] { false, true, false, true }));
        Assert.That(events.Select(item => item.At), Is.EqualTo(new[] { 200, 240, 260, 460 }).Within(10));
        Assert.That(events[2].At - events[1].At, Is.GreaterThanOrEqualTo(19));
    }

    [Test]
    public async Task Simultaneous_repeated_notes_get_separate_pulses_without_shifting_later_notes()
    {
        var sequence = new DanceSequence();
        var origin = Stopwatch.GetTimestamp() - Milliseconds(2000);
        sequence.BeginRecording(origin);
        for (var index = 0; index < 3; index++)
            sequence.Record(new(DanceDirection.Left, origin + Milliseconds(200), .9));
        sequence.Record(new(DanceDirection.Up, origin + Milliseconds(400), .9));
        var start = Stopwatch.GetTimestamp();
        sequence.BeginPlayback(start);
        sequence.AdvanceAudio(start);
        var events = new List<(DanceDirection Direction, bool Up, double At)>();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await WorkingSession.ReplayDanceAsync(sequence, (direction, up) =>
            events.Add((direction, up, (Stopwatch.GetTimestamp() - start) * 1000d / Stopwatch.Frequency)),
            cancellation.Token);

        var leftEvents = events.Where(item => item.Direction == DanceDirection.Left).ToArray();
        Assert.That(leftEvents.Select(item => item.Up),
            Is.EqualTo(new[] { false, true, false, true, false, true }));
        for (var index = 1; index < leftEvents.Length; index++)
            Assert.That(leftEvents[index].At - leftEvents[index - 1].At, Is.GreaterThanOrEqualTo(.9));
        Assert.That(events.Single(item => item.Direction == DanceDirection.Up && !item.Up).At,
            Is.EqualTo(400).Within(10));
    }

    [Test]
    public async Task Cancellation_during_the_release_interval_prevents_the_next_press()
    {
        var sequence = new DanceSequence();
        var origin = Stopwatch.GetTimestamp() - Milliseconds(2000);
        sequence.BeginRecording(origin);
        sequence.Record(new(DanceDirection.Left, origin + Milliseconds(200), .9));
        sequence.Record(new(DanceDirection.Left, origin + Milliseconds(260), .9));
        var start = Stopwatch.GetTimestamp();
        sequence.BeginPlayback(start);
        sequence.AdvanceAudio(start);
        var events = new List<bool>();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var playback = WorkingSession.ReplayDanceAsync(sequence, (_, up) =>
        {
            events.Add(up);
            if (up)
                cancellation.Cancel();
        }, cancellation.Token, keyPressMilliseconds: 80);
        try
        {
            await playback;
            Assert.Fail("Playback should be canceled during the release interval.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        Assert.That(events, Is.EqualTo(new[] { false, true }));
    }

    [Test]
    public async Task Playback_immediately_emits_notes_advanced_before_the_detected_start()
    {
        var sequence = new DanceSequence();
        var origin = Stopwatch.GetTimestamp() - Milliseconds(2000);
        sequence.BeginRecording(origin);
        sequence.Record(new(DanceDirection.Left, origin + Milliseconds(10), .9));
        sequence.Record(new(DanceDirection.Right, origin + Milliseconds(20), .9));
        sequence.Record(new(DanceDirection.Up, origin + Milliseconds(400), .9));
        var start = Stopwatch.GetTimestamp();
        sequence.BeginPlayback(start);
        sequence.AdvanceAudio(start);
        var events = new List<(DanceDirection Direction, bool Up, long Timestamp)>();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await WorkingSession.ReplayDanceAsync(sequence,
            (direction, up) => events.Add((direction, up, Stopwatch.GetTimestamp())), cancellation.Token, -100);
        var presses = events.Where(item => !item.Up).ToArray();
        Assert.That(presses.Select(item => item.Direction),
            Is.EqualTo(new[] { DanceDirection.Left, DanceDirection.Right, DanceDirection.Up }));
        Assert.That((presses[1].Timestamp - start) * 1000d / Stopwatch.Frequency, Is.LessThan(150));
        Assert.That((presses[2].Timestamp - start) * 1000d / Stopwatch.Frequency,
            Is.EqualTo(300).Within(35));
        Assert.That(events.Count(item => item.Up), Is.EqualTo(3));
    }

    [Test]
    public async Task Playback_waits_for_the_delayed_final_recognition()
    {
        var sequence = new DanceSequence();
        var origin = Stopwatch.GetTimestamp() - Milliseconds(1000);
        sequence.BeginRecording(origin);
        var start = Stopwatch.GetTimestamp();
        sequence.BeginPlayback(start);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var events = new List<(DanceDirection Direction, bool Up)>();
        var playback = WorkingSession.ReplayDanceAsync(sequence,
            (direction, up) => events.Add((direction, up)), cancellation.Token);
        await Task.Delay(20, cancellation.Token);
        Assert.That(playback.IsCompleted, Is.False);
        sequence.Record(new(DanceDirection.Up, origin + Milliseconds(100), .9));
        sequence.AdvanceAudio(start);
        await playback;
        Assert.That(events, Is.EqualTo(new[]
        {
            (DanceDirection.Up, false), (DanceDirection.Up, true)
        }));
    }

    [Test]
    public void Cancellation_releases_the_current_key_and_prevents_later_presses()
    {
        var sequence = new DanceSequence();
        var origin = Stopwatch.GetTimestamp() - Milliseconds(2000);
        sequence.BeginRecording(origin);
        sequence.Record(new(DanceDirection.Up, origin + Milliseconds(10), .9));
        sequence.Record(new(DanceDirection.Left, origin + Milliseconds(300), .9));
        var start = Stopwatch.GetTimestamp();
        sequence.BeginPlayback(start);
        sequence.AdvanceAudio(start);
        using var cancellation = new CancellationTokenSource();
        var events = new List<(DanceDirection Direction, bool Up)>();
        Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await WorkingSession.ReplayDanceAsync(sequence, (direction, up) =>
            {
                events.Add((direction, up));
                if (!up)
                    cancellation.Cancel();
            }, cancellation.Token));
        Assert.That(events, Is.EqualTo(new[]
        {
            (DanceDirection.Up, false), (DanceDirection.Up, true)
        }));
    }

    private static short[] ReadTemplate(string name)
    {
        var assembly = typeof(DanceAudioRecognizer).Assembly;
        var resource = assembly.GetManifestResourceNames().Single(resourceName =>
            resourceName.EndsWith($".Audio.Templates.{name}.wav", StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(resource)!;
        using var templateStream = new MemoryStream();
        stream.CopyTo(templateStream);
        return ReadSamples(templateStream.ToArray());
    }

    private static List<DanceAudioMatch> RecognizeRecording(short[] samples, int packetFrames)
    {
        var matches = new List<DanceAudioMatch>();
        var origin = Milliseconds(10000);
        var recognizer = new DanceAudioRecognizer((DanceAudioMatch match) =>
            matches.Add(match with { Timestamp = match.Timestamp - origin }));
        for (var index = 0; index < samples.Length; index += packetFrames * 2)
        {
            var length = Math.Min(packetFrames * 2, samples.Length - index);
            recognizer.Process(samples.AsSpan(index, length).ToArray(),
                origin + Milliseconds(index / 96d));
        }
        recognizer.AdvanceSilence(origin + Milliseconds(samples.Length / 96d + 700));
        return matches;
    }

    private static short[] ReadSamples(byte[] wave)
    {
        using var stream = new MemoryStream(wave);
        using var reader = new BinaryReader(stream);
        stream.Position = 12;
        while (stream.Position + 8 <= stream.Length)
        {
            var id = new string(reader.ReadChars(4));
            var length = reader.ReadInt32();
            if (id == "data")
                return MemoryMarshal.Cast<byte, short>(reader.ReadBytes(length)).ToArray();
            stream.Position += length + (length & 1);
        }
        throw new InvalidDataException("WAV has no data chunk.");
    }

    private static CapturedFrame CreateFrame(Mat template, int x, int y)
    {
        using var image = new Mat(1080, 1920, MatType.CV_8UC4, new Scalar(17, 31, 49, 255));
        using var target = new Mat(image, new Rect(x, y, template.Width, template.Height));
        using var bgra = new Mat();
        Cv2.CvtColor(template, bgra, ColorConversionCodes.BGR2BGRA);
        bgra.CopyTo(target);
        var pixels = new byte[image.Width * image.Height * 4];
        Marshal.Copy(image.Data, pixels, 0, pixels.Length);
        return new(1, image.Width, image.Height, pixels);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint window, int index);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, int message, nint wParam, nint lParam);
}
