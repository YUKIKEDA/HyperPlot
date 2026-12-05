using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HyperPlot.Interaction;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace HyperPlot.Wpf.Tests;

/// <summary>
/// The mark of the tick that <see cref="HyperPlotView"/> gives <see cref="PlotEngine.RenderFrame"/>: the dispatcher's count
/// of <c>CompositionTarget.Rendering</c> events, which <see cref="HostResources"/> moves before the views' handlers (design
/// §7.2 "フレームの時機", §8.4 "印のある使い手", §10 "WPF の印", Issue #747). The tests run real <c>Rendering</c> events and
/// also print what WPF passed as <c>RenderingEventArgs.RenderingTime</c>, the mark before Issue #747, and the desktop
/// compositor's refreshes between the events. They pump the dispatcher in real time, so their class runs alone (rule
/// testing).
/// </summary>
/// <remarks>
/// Each test adds its handler to <c>Rendering</c> while no view of the dispatcher is hooked, so the resources' handler and
/// the views' come after it: a sample read in an event holds what the event before left, the count of that event and the
/// backend's tick after its views drew.
/// </remarks>
[Collection(WpfThread.Collection)]
public sealed class RenderingMarkTests(WpfThread wpf)
{
    // A few hundred events: about 5 s at 60 Hz. The bound is 12 times that, for a runner that renders at a lower rate.
    private const int Events = 300;

    // Events of two views in a row, before they all go idle and after they hook again.
    private const int InARow = 30;

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Over consecutive real <c>Rendering</c> events, a view that draws at each passes a mark other than the one before, the
    /// event's count, and enters a tick other than the one before (design §10 "WPF の印").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A 320 × 200 window with a view of a line plot of 1,000 points, on the dispatcher's backend, so that its frames show
    ///   through <c>D3DImage</c> as an application's do.
    ///
    /// Steps:
    /// - Show the window and run the dispatcher until 301 events came after the view's first frame, at most 60 s (a watchdog
    ///   ends the wait). At each of them, read <c>RenderingTime</c>, the time on <see cref="TimeProvider.System"/>, the
    ///   refresh count of the desktop compositor (<c>DwmGetCompositionTimingInfo</c>'s <c>cRefresh</c>, a count of the
    ///   display's refreshes that WPF does not make), the resources' mark, the backend's tick number and its mark, and the
    ///   view's frames drawn; then zoom by 2 or by 0.5 in turn, so that the view draws a frame in the event.
    /// - Print the count of events, of distinct <c>RenderingTime</c> values, and of events whose value is the one before's;
    ///   for each such repeat (the first 20), the time between the two events and whether the refresh count changed; the
    ///   intervals between events, between distinct values, and the refreshes between events (minimum, median, maximum).
    ///
    /// Expected:
    /// - The 301 events came within the bound, and the view drew frames: the record is of the drawing an application sees.
    /// - In each of the 300 events between them, the resources' mark moved by one, the tick's mark is the event's mark, other
    ///   than the event before's, and the tick number moved by one: the view entered a new tick in each event, at which it
    ///   drew or which it skipped. A view called before the resources' handler would pass the event before's mark.
    /// - Whether <c>RenderingTime</c> repeats is printed, not asserted: on CI's windows-latest no value of 600 events
    ///   repeated, and every step was a multiple of 15.625 ms (Issue #747).
    /// </remarks>
    [Fact]
    [Trait("Category", "OsTiming")]
    public void Rendering_ConsecutiveEvents_EachEventANewMarkAndTick()
    {
        var record = wpf.Run(() =>
        {
            using var scene = new Scene(1);
            return Pump(scene, Events + 1, record =>
            {
                Zoom(scene.Views[0], record.Count);
                return true;
            });
        });
        TestContext.Current.TestOutputHelper?.WriteLine(record.Report());

        Assert.True(record.Full, $"Only {record.Count} Rendering events came within {Bound.TotalSeconds} s ({Events + 1} expected).");
        AssertOneTickAnEvent(record, 0, record.Count - 1);
        Assert.True(
            record.Last.Drawn > record.Samples[0].Drawn,
            $"The view drew no frame during the {Events} events ({record.Samples[0].Drawn} drawn before them)."
        );
    }

    /// <summary>
    /// Two views of one dispatcher pass the same mark in one real <c>Rendering</c> event and enter one tick (design §10 "WPF
    /// の印").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A 320 × 200 window with two views side by side, each of a line plot of 1,000 points, on the dispatcher's backend.
    ///
    /// Steps:
    /// - Show the window and run the dispatcher until 31 events came after both views' first frames, at most 60 s. At each,
    ///   read what the first test reads, with both views' frames drawn; then zoom both, so that both draw in the event.
    ///
    /// Expected:
    /// - The 31 events came within the bound, and both views drew frames.
    /// - In each of the 30 events between them, the resources' mark moved by one, the tick's mark is the event's mark, and
    ///   the tick number moved by exactly one: both views entered, and a view that passed another mark than the other's
    ///   would have started a second tick.
    /// </remarks>
    [Fact]
    [Trait("Category", "OsTiming")]
    public void Rendering_TwoViews_PassOneMarkAndEnterOneTick()
    {
        var record = wpf.Run(() =>
        {
            using var scene = new Scene(2);
            return Pump(scene, InARow + 1, record =>
            {
                Zoom(scene.Views[0], record.Count);
                Zoom(scene.Views[1], record.Count);
                return true;
            });
        });
        TestContext.Current.TestOutputHelper?.WriteLine(record.Report());

        Assert.True(record.Full, $"Only {record.Count} Rendering events came within {Bound.TotalSeconds} s ({InARow + 1} expected).");
        AssertOneTickAnEvent(record, 0, record.Count - 1);
        Assert.True(
            record.Last.Drawn > record.Samples[0].Drawn && record.Last.OtherDrawn > record.Samples[0].OtherDrawn,
            $"A view drew no frame during the {InARow} events: {record.Samples[0].Drawn} → {record.Last.Drawn} and {record.Samples[0].OtherDrawn} → {record.Last.OtherDrawn}."
        );
    }

    /// <summary>
    /// After every view of the dispatcher unhooked, the resources' handler is off <c>Rendering</c>; a view that hooks again
    /// adds it back before itself, so the views of an event still share the event's mark (design §8.4 "印のある使い手", §10
    /// "WPF の印").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The second test's window of two views.
    ///
    /// Steps:
    /// - Show the window and run the dispatcher, at most 60 s, reading at each event what the second test reads. For 30
    ///   events after both views' first frames, zoom both. Then zoom neither until both views have unhooked, and read
    ///   whether the resources are hooked. In that event, zoom the second view, then the first, so that the second hooks
    ///   first. Zoom both for 30 more events.
    ///
    /// Expected:
    /// - The resources were not hooked once both views had unhooked.
    /// - In each of the 30 events before the views went idle and of the 30 after they hooked again, the resources' mark
    ///   moved by one, the tick's mark is the event's mark, and the tick number moved by exactly one. Without the
    ///   resources' handler back, the mark would not move; with it after a view's, that view would pass the event before's
    ///   mark.
    /// - Both views drew frames after they hooked again.
    /// </remarks>
    [Fact]
    [Trait("Category", "OsTiming")]
    public void Rendering_ViewHookedAfterAllUnhooked_GetsTheEventsMark()
    {
        var idle = false;
        var hookedWhenIdle = true;
        var again = -1;
        var record = wpf.Run(() =>
        {
            using var scene = new Scene(2);
            var (first, second) = (scene.Views[0], scene.Views[1]);
            return Pump(scene, (4 * InARow) + 1_000, record =>
            {
                if (record.Count <= InARow)
                {
                    Zoom(first, record.Count);
                    Zoom(second, record.Count);
                    return true;
                }

                if (again < 0)
                {
                    if (first.Hooked || second.Hooked)
                    {
                        return true;
                    }

                    (idle, hookedWhenIdle) = (true, first.Host.Hooked);

                    // The second view hooks first, while the resources' handler is off: it must add that handler back
                    // before its own. Neither runs in this event, whose handlers WPF took before.
                    Zoom(second, record.Count);
                    Zoom(first, record.Count);
                    again = record.Count - 1;
                    return true;
                }

                Zoom(first, record.Count);
                Zoom(second, record.Count);
                return record.Count - 1 < again + 1 + InARow;
            });
        });
        TestContext.Current.TestOutputHelper?.WriteLine(record.Report());

        Assert.True(idle, $"The two views did not both unhook within {Bound.TotalSeconds} s ({record.Count} events).");
        Assert.False(hookedWhenIdle, "The resources' handler stayed on Rendering after every view unhooked.");
        Assert.True(
            record.Count - 1 == again + 1 + InARow,
            $"Only {record.Count - 2 - again} events came within {Bound.TotalSeconds} s after the views hooked again ({InARow} expected)."
        );
        AssertOneTickAnEvent(record, 0, InARow);
        AssertOneTickAnEvent(record, again + 1, record.Count - 1);
        var (hooked, last) = (record.Samples[again + 1], record.Last);
        Assert.True(
            last.Drawn > hooked.Drawn && last.OtherDrawn > hooked.OtherDrawn,
            $"A view drew no frame after the views hooked again: {hooked.Drawn} → {last.Drawn} and {hooked.OtherDrawn} → {last.OtherDrawn}."
        );
    }

    /// <summary>
    /// Asserts that in each event between two samples, from the one at <paramref name="first"/> to the one at
    /// <paramref name="last"/>, the resources' mark moved by one, the views passed it, other than the event before's, and
    /// they entered one new tick.
    /// </summary>
    private static void AssertOneTickAnEvent(Record record, int first, int last)
    {
        for (var k = first; k < last; k++)
        {
            var (before, after) = (record.Samples[k], record.Samples[k + 1]);
            Assert.True(
                after.Mark == before.Mark + TimeSpan.FromTicks(1)
                    && after.Stamp == after.Mark
                    && after.Stamp != before.Stamp
                    && after.Number == before.Number + 1,
                $"Event {k}: the resources' mark {before.Mark.Ticks} → {after.Mark.Ticks}, the tick's mark {before.Stamp?.Ticks} → {after.Stamp?.Ticks}, the tick number {before.Number} → {after.Number} (one more mark, the tick's mark the event's, and one more tick expected)."
            );
        }
    }

    /// <summary>Zooms a view by 2 or by 0.5 in turn about its middle, so that it draws a frame at the next tick.</summary>
    private static void Zoom(HyperPlotView view, int turn)
    {
        var center = new System.Numerics.Vector2(view.Engine.Width / 2f, view.Engine.Height / 2f);
        view.Engine.Views.ZoomAt(new PanelId(0, 0), center, turn % 2 == 0 ? 0.5 : 2, animate: false);
    }

    /// <summary>
    /// Shows the scene's window and runs the dispatcher until <paramref name="step"/> returns false, the record is full, or
    /// the bound passes. At each <c>Rendering</c> event after every view of the scene drew its first frame, records a
    /// sample, then calls <paramref name="step"/>.
    /// </summary>
    private static Record Pump(Scene scene, int capacity, Func<Record, bool> step)
    {
        var view = scene.Views[0];
        var (host, tick) = (view.Host, view.Backend.Tick);
        var record = new Record(capacity);
        var frame = new DispatcherFrame();
        var watchdog = new DispatcherTimer(Bound, DispatcherPriority.Send, (_, _) => frame.Continue = false, view.Dispatcher);
        void OnRendering(object? sender, EventArgs e)
        {
            if (!frame.Continue || record.Full || scene.Views.Any(v => v.FramesDrawn == 0))
            {
                return;
            }

            record.Add(
                new Sample(
                    ((RenderingEventArgs)e).RenderingTime,
                    TimeProvider.System.GetTimestamp(),
                    Refresh(out var result),
                    result,
                    host.Mark,
                    tick.Number,
                    tick.Stamp,
                    view.FramesDrawn,
                    scene.Views.Length > 1 ? scene.Views[1].FramesDrawn : 0
                )
            );
            if (!step(record) || record.Full)
            {
                frame.Continue = false;
            }
        }

        // Before the window shows, with no view hooked: the resources add their handler when the first view hooks, after
        // this one, and keep it until no view is hooked, so a view that hooks again comes after this one too.
        Assert.False(host.Hooked, "A view of the dispatcher was hooked before the test, so the test's handler would come after the resources'.");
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

    /// <summary>
    /// What one <c>Rendering</c> event brought, read before the resources' handler and the views' of the event ran: the
    /// resources' mark, the tick, and the frames drawn are what the event before left.
    /// </summary>
    private readonly record struct Sample(
        TimeSpan RenderingTime,
        long At,
        ulong Refresh,
        HRESULT RefreshResult,
        TimeSpan Mark,
        long Number,
        TimeSpan? Stamp,
        int Drawn,
        int OtherDrawn
    );

    /// <summary>The events recorded, in order, and the report printed from them.</summary>
    private sealed class Record(int capacity)
    {
        public Sample[] Samples { get; } = new Sample[capacity];

        public int Count { get; private set; }

        public bool Full => Count == Samples.Length;

        /// <summary>Gets the last event recorded, not the last element of <see cref="Samples"/>, which a test that stops early leaves empty.</summary>
        public Sample Last => Samples[Count - 1];

        public void Add(Sample sample) => Samples[Count++] = sample;

        public string Report()
        {
            var text = new StringBuilder();
            var culture = CultureInfo.InvariantCulture;
            if (Count < 2)
            {
                return $"Rendering: {Count} events.";
            }

            var events = Samples.AsSpan(0, Count);
            var repeats = new List<int>();
            for (var k = 1; k < Count; k++)
            {
                if (Samples[k].RenderingTime == Samples[k - 1].RenderingTime)
                {
                    repeats.Add(k);
                }
            }

            var distinct = events.ToArray().Select(s => s.RenderingTime).Distinct().Count();
            var refreshRead = events[0].RefreshResult.SUCCEEDED;
            _ = text.AppendLine(
                culture,
                $"Rendering: {Count} events in {Milliseconds(events[0].At, events[^1].At):F1} ms; {distinct} distinct RenderingTime values; {repeats.Count} events whose RenderingTime is the event before's."
            );
            _ = text.AppendLine(
                culture,
                $"Views: marks {events[0].Mark.Ticks} → {events[^1].Mark.Ticks}; ticks {events[0].Number} → {events[^1].Number}; frames drawn {events[^1].Drawn - events[0].Drawn} and {events[^1].OtherDrawn - events[0].OtherDrawn}."
            );
            _ = text.AppendLine(
                refreshRead
                    ? string.Create(culture, $"DWM refresh count: {events[0].Refresh} → {events[^1].Refresh}.")
                    : string.Create(
                        culture,
                        $"DWM refresh count not read: DwmGetCompositionTimingInfo returned 0x{events[0].RefreshResult.Value:X8}."
                    )
            );

            var sameRefresh = 0;
            var printed = 0;
            foreach (var k in repeats)
            {
                var oneRefresh = refreshRead && Samples[k].Refresh == Samples[k - 1].Refresh;
                sameRefresh += oneRefresh ? 1 : 0;
                if (printed++ < 20)
                {
                    _ = text.AppendLine(
                        culture,
                        $"  Repeat at event {k}: RenderingTime {Samples[k].RenderingTime.TotalMilliseconds:F3} ms, {Milliseconds(Samples[k - 1].At, Samples[k].At):F3} ms after event {k - 1}; refresh count {Samples[k - 1].Refresh} → {Samples[k].Refresh}."
                    );
                }
            }

            _ = text.AppendLine(
                culture,
                $"Repeats in one DWM refresh: {(refreshRead ? sameRefresh.ToString(culture) : "not read")} of {repeats.Count}."
            );

            var gaps = new double[Count - 1];
            for (var k = 1; k < Count; k++)
            {
                gaps[k - 1] = Milliseconds(Samples[k - 1].At, Samples[k].At);
            }

            _ = text.AppendLine(culture, $"Time between events (ms): {Spread(gaps)}.");
            var steps = new List<double>();
            var refreshes = new List<double>();
            for (var k = 1; k < Count; k++)
            {
                if (Samples[k].RenderingTime != Samples[k - 1].RenderingTime)
                {
                    steps.Add((Samples[k].RenderingTime - Samples[k - 1].RenderingTime).TotalMilliseconds);
                }

                if (refreshRead)
                {
                    refreshes.Add(Samples[k].Refresh - (double)Samples[k - 1].Refresh);
                }
            }

            _ = text.AppendLine(
                culture,
                $"RenderingTime step between distinct values (ms): {Spread([.. steps])}; steps below 0: {steps.Count(m => m < 0)}."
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

    /// <summary>A window with one view of a line plot, or two side by side, not shown until <see cref="Show"/>.</summary>
    private sealed class Scene : IDisposable
    {
        private readonly Column<float> _y;

        public Scene(int views)
        {
            _y = Column.Wrap(Enumerable.Range(0, 1000).Select(i => MathF.Sin(i * 0.02f) * 10).ToArray());
            var table = DataTable.Create().Add("x", Column.Uniform(0, 1, 1000)).Add("y", _y).Build();
            var grid = new Grid();
            var made = new List<HyperPlotView>();
            for (var i = 0; i < views; i++)
            {
                // The dispatcher's backend, as the views of HyperPlotViewTests take: a backend of its own each made the
                // device-loss and shared-texture tests that follow fail in most runs (Issue #299).
                var view = new HyperPlotView(HostResources.ForCurrentThread().Backend)
                {
                    Spec = HyperPlot.Plot.Create(table).Line(table.Col<double>("x"), table.Col<float>("y")).Build(),
                };
                grid.ColumnDefinitions.Add(new ColumnDefinition());
                Grid.SetColumn(view, i);
                _ = grid.Children.Add(view);
                made.Add(view);
            }

            Views = [.. made];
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
                Content = grid,
            };
        }

        public HyperPlotView[] Views { get; }

        public Window Window { get; }

        public void Show() => Window.Show();

        public void Dispose()
        {
            Window.Close();
            foreach (var view in Views)
            {
                view.Dispose();
            }

            _y.Dispose();
        }
    }
}
