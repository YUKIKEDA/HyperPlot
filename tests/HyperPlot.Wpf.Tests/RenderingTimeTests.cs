using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using HyperPlot.Interaction;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace HyperPlot.Wpf.Tests;

/// <summary>
/// What WPF passes as <c>RenderingEventArgs.RenderingTime</c>, the mark of the tick that <see cref="HyperPlotView"/> gives
/// <see cref="PlotEngine.RenderFrame"/> (design §8.4 "同じ印でもう一度入った使い手", "同じ印が続くとき", §10 "WPF の印", Issue
/// #747): whether two <c>CompositionTarget.Rendering</c> events in a row bring the same value. The test pumps the dispatcher in
/// real time, so its class runs alone (rule testing).
/// </summary>
[Collection(WpfThread.Collection)]
public sealed class RenderingTimeTests(WpfThread wpf)
{
    // A few hundred events: about 5 s at 60 Hz. The bound is 12 times that, for a runner that renders at a lower rate.
    private const int Events = 300;

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Records <c>RenderingTime</c> over consecutive <c>Rendering</c> events while a view draws a new frame at each, prints
    /// what it saw, and checks that an event that repeats the mark of the one before draws a stage of the same tick (design
    /// §8.4 "tick の中の段").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A 320 × 200 window with a view of a line plot of 1,000 points, on the dispatcher's backend, so that its frames show
    ///   through <c>D3DImage</c> as an application's do. The test's handler is on <c>Rendering</c> before the view's, so each
    ///   event reads the backend's tick as the view's draw at the event before left it.
    ///
    /// Steps:
    /// - Show the window and run the dispatcher until 300 events came after the view's first frame, at most 60 s (a watchdog
    ///   ends the wait). At each of them, read
    ///   <c>RenderingTime</c>, the time on <see cref="TimeProvider.System"/>, the refresh count of the desktop compositor
    ///   (<c>DwmGetCompositionTimingInfo</c>'s <c>cRefresh</c>, a count of the display's refreshes that WPF does not make),
    ///   the backend's tick number, cache frame, and stage, and the view's frames drawn; then zoom by 2 or by 0.5 in turn,
    ///   so that the view draws a frame at the next event.
    /// - Print the count of events, of distinct marks, and of events whose mark is the one before's; for each such repeat
    ///   (the first 20), the time between the two events and whether the refresh count changed between them; the intervals
    ///   between events and between distinct marks (minimum, median, maximum).
    ///
    /// Expected:
    /// - The 300 events came within the bound, and the view drew frames: the record is of the drawing an application sees.
    /// - For each repeat at which the view drew at both events, the second draw started no tick and did not move the cache's
    ///   frame, and its stage is a new one (design §10 "WPF の印": "出すなら、2 回目が tick の中の段になり、キャッシュのフレ
    ///   ームを進めないこと").
    /// - Whether repeats come, and whether they fall in one refresh, is printed, not asserted: it is WPF's and the machine's,
    ///   and the design asks for the record (§10 "WPF の印"). A run with no repeat checks the last item on none, and says so.
    /// </remarks>
    [Fact]
    [Trait("Category", "OsTiming")]
    public void Rendering_ConsecutiveEvents_RecordsRepeatedMarks()
    {
        var output = TestContext.Current.TestOutputHelper;
        var record = wpf.Run(RecordEvents);
        output?.WriteLine(record.Report());

        Assert.True(record.Count == Events, $"Only {record.Count} Rendering events came within {Bound.TotalSeconds} s ({Events} expected).");
        Assert.True(
            record.Samples[Events - 1].Drawn > record.Samples[0].Drawn,
            $"The view drew no frame during the {Events} events ({record.Samples[0].Drawn} drawn before them)."
        );
        foreach (var k in record.Repeats())
        {
            if (!record.DrewAt(k - 1) || !record.DrewAt(k))
            {
                continue;
            }

            var (before, after) = (record.Samples[k], record.Samples[k + 1]);
            Assert.True(
                (after.Number, after.Frame) == (before.Number, before.Frame) && after.Stage > before.Stage,
                $"The draw at event {k}, whose mark {before.Mark.Ticks} is event {k - 1}'s, did not draw a stage of the same tick: tick {before.Number} → {after.Number}, cache frame {before.Frame} → {after.Frame}, stage {before.Stage} → {after.Stage}."
            );
        }
    }

    private static Record RecordEvents()
    {
        using var scene = new Scene();
        var view = scene.View;
        var tick = view.Backend.Tick;
        var record = new Record();
        var frame = new DispatcherFrame();
        var watchdog = new DispatcherTimer(Bound, DispatcherPriority.Send, (_, _) => frame.Continue = false, view.Dispatcher);
        void OnRendering(object? sender, EventArgs e)
        {
            // The record starts once the view has drawn its first frame: it is laid out, sized, and hooked, after this handler.
            if (record.Count == Events || view.FramesDrawn == 0)
            {
                return;
            }

            record.Add(
                new Sample(
                    ((RenderingEventArgs)e).RenderingTime,
                    TimeProvider.System.GetTimestamp(),
                    Refresh(out var result),
                    result,
                    tick.Number,
                    tick.Frame,
                    tick.Stage,
                    view.FramesDrawn
                )
            );
            var center = new System.Numerics.Vector2(view.Engine.Width / 2f, view.Engine.Height / 2f);
            view.Engine.Views.ZoomAt(new PanelId(0, 0), center, record.Count % 2 == 0 ? 0.5 : 2, animate: false);
            if (record.Count == Events)
            {
                frame.Continue = false;
            }
        }

        // Before the window shows: the view hooks on its Loaded, after this handler, and a view that hooks again goes last too.
        CompositionTarget.Rendering += OnRendering;
        try
        {
            scene.Show();
            Dispatcher.PushFrame(frame);
        }
        finally
        {
            CompositionTarget.Rendering -= OnRendering;
            watchdog.Stop();
        }

        return record;
    }

    /// <summary>Returns the desktop compositor's count of the display's refreshes, or 0 when it cannot be read.</summary>
    private static unsafe ulong Refresh(out HRESULT result)
    {
        var timing = new DWM_TIMING_INFO { cbSize = (uint)sizeof(DWM_TIMING_INFO) };

        // Since Windows 8.1 the compositor's timing is the desktop's, read with no window.
        result = DwmGetCompositionTimingInfo(HWND.NULL, &timing);
        return result.SUCCEEDED ? timing.cRefresh : 0;
    }

    /// <summary>What one <c>Rendering</c> event brought, read before the view's handler of the event ran.</summary>
    private readonly record struct Sample(
        TimeSpan Mark,
        long At,
        ulong Refresh,
        HRESULT RefreshResult,
        long Number,
        long Frame,
        long Stage,
        int Drawn
    );

    /// <summary>The events recorded, in order, and the report printed from them.</summary>
    private sealed class Record
    {
        public Sample[] Samples { get; } = new Sample[Events];

        public int Count { get; private set; }

        public void Add(Sample sample) => Samples[Count++] = sample;

        /// <summary>Returns the events whose mark is the one before's.</summary>
        public IEnumerable<int> Repeats()
        {
            for (var k = 1; k < Count; k++)
            {
                if (Samples[k].Mark == Samples[k - 1].Mark)
                {
                    yield return k;
                }
            }
        }

        /// <summary>
        /// Returns whether the view drew a frame at an event, which the next event's count shows; false for the last event.
        /// </summary>
        public bool DrewAt(int k) => k + 1 < Count && Samples[k + 1].Drawn > Samples[k].Drawn;

        public string Report()
        {
            var text = new StringBuilder();
            var culture = CultureInfo.InvariantCulture;
            if (Count < 2)
            {
                return $"Rendering: {Count} events.";
            }

            var events = Samples.AsSpan(0, Count);
            var repeats = Repeats().ToList();
            var distinct = events.ToArray().Select(s => s.Mark).Distinct().Count();
            var refreshRead = events[0].RefreshResult.SUCCEEDED;
            _ = text.AppendLine(
                culture,
                $"Rendering: {Count} events in {Milliseconds(events[0].At, events[^1].At):F1} ms; {distinct} distinct RenderingTime values; {repeats.Count} events whose RenderingTime is the event before's."
            );
            _ = text.AppendLine(
                culture,
                $"View: {events[^1].Drawn - events[0].Drawn} frames drawn; ticks {events[0].Number} → {events[^1].Number}; cache frames {events[0].Frame} → {events[^1].Frame}; stages {events[0].Stage} → {events[^1].Stage}."
            );
            _ = text.AppendLine(
                refreshRead
                    ? string.Create(culture, $"DWM refresh count: {events[0].Refresh} → {events[^1].Refresh}.")
                    : string.Create(
                        culture,
                        $"DWM refresh count not read: DwmGetCompositionTimingInfo returned 0x{events[0].RefreshResult.Value:X8}."
                    )
            );

            var checkedRepeats = 0;
            var sameRefresh = 0;
            var printed = 0;
            foreach (var k in repeats)
            {
                var drewBoth = DrewAt(k - 1) && DrewAt(k);
                checkedRepeats += drewBoth ? 1 : 0;
                var oneRefresh = refreshRead && Samples[k].Refresh == Samples[k - 1].Refresh;
                sameRefresh += oneRefresh ? 1 : 0;
                if (printed++ < 20)
                {
                    _ = text.AppendLine(
                        culture,
                        $"  Repeat at event {k}: RenderingTime {Samples[k].Mark.TotalMilliseconds:F3} ms, {Milliseconds(Samples[k - 1].At, Samples[k].At):F3} ms after event {k - 1}; refresh count {Samples[k - 1].Refresh} → {Samples[k].Refresh}; the view drew at both {drewBoth}."
                    );
                }
            }

            _ = text.AppendLine(
                culture,
                $"Repeats in one DWM refresh: {(refreshRead ? sameRefresh.ToString(culture) : "not read")} of {repeats.Count}; repeats at which the view drew at both events (checked as stages): {checkedRepeats}."
            );

            var gaps = new double[Count - 1];
            for (var k = 1; k < Count; k++)
            {
                gaps[k - 1] = Milliseconds(Samples[k - 1].At, Samples[k].At);
            }

            _ = text.AppendLine(culture, $"Time between events (ms): {Spread(gaps)}.");
            var marks = new List<double>();
            var refreshes = new List<double>();
            for (var k = 1; k < Count; k++)
            {
                if (Samples[k].Mark != Samples[k - 1].Mark)
                {
                    marks.Add((Samples[k].Mark - Samples[k - 1].Mark).TotalMilliseconds);
                }

                if (refreshRead)
                {
                    refreshes.Add(Samples[k].Refresh - (double)Samples[k - 1].Refresh);
                }
            }

            _ = text.AppendLine(
                culture,
                $"RenderingTime step between distinct values (ms): {Spread([.. marks])}; steps below 0: {marks.Count(m => m < 0)}."
            );
            if (refreshRead)
            {
                _ = text.AppendLine(
                    culture,
                    $"DWM refreshes between events: {Spread([.. refreshes])}; events with no refresh since the one before: {refreshes.Count(r => r == 0)}."
                );
            }

            return text.ToString();

            static double Milliseconds(long from, long to) => TimeProvider.System.GetElapsedTime(from, to).TotalMilliseconds;
        }

        private static string Spread(double[] values)
        {
            if (values.Length == 0)
            {
                return "none";
            }

            var sorted = values.Order().ToArray();
            return string.Create(
                CultureInfo.InvariantCulture,
                $"min {sorted[0]:F3}, median {sorted[sorted.Length / 2]:F3}, max {sorted[^1]:F3} ({sorted.Length} values)"
            );
        }
    }

    /// <summary>A window with a view of a line plot, not shown until <see cref="Show"/>.</summary>
    private sealed class Scene : IDisposable
    {
        private readonly Column<float> _y;

        public Scene()
        {
            _y = Column.Wrap(Enumerable.Range(0, 1000).Select(i => MathF.Sin(i * 0.02f) * 10).ToArray());
            var table = DataTable.Create().Add("x", Column.Uniform(0, 1, 1000)).Add("y", _y).Build();

            // The dispatcher's backend, as the views of HyperPlotViewTests take: a backend of its own each made the device-loss
            // and shared-texture tests that follow fail in most runs (Issue #299).
            View = new HyperPlotView(HostResources.ForCurrentThread().Backend)
            {
                Spec = HyperPlot.Plot.Create(table).Line(table.Col<double>("x"), table.Col<float>("y")).Build(),
            };
            Window = new Window
            {
                Width = 320,
                Height = 200,
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                ShowActivated = false,
                Left = 0,
                Top = 0,
                Content = View,
            };
        }

        public HyperPlotView View { get; }

        public Window Window { get; }

        public void Show() => Window.Show();

        public void Dispose()
        {
            Window.Close();
            View.Dispose();
            _y.Dispose();
        }
    }
}
