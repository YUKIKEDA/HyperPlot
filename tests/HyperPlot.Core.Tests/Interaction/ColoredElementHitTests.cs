using System.Numerics;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>
/// The hit test of the error bars and the bars colored one by one by a number (design §6.3 "エラーバー", Issue #810
/// Decision 1, Issue #811): they answer only the elements drawn, from the pixels the recording mapped, checked against every
/// row mapped to the screen with <see cref="PlotEngine.ViewToPixel"/>.
/// </summary>
public sealed class ColoredElementHitTests
{
    private const float Cap = 3;
    private static readonly PanelId Panel = new(0, 0);

    /// <summary>
    /// Error bars over a numeric x colored by a number answer the brute force over the bars drawn: in X mode the nearest x,
    /// the later row on equal x; in XY the nearest bar or cap within the radius, with the caps measured past 4W too; never a
    /// row whose color or end is NaN, nor one off the screen (Issue #810 Decision 1).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Rows in pairs of the same x (2 · k / 10 for k from 0 to rows / 2), over x domain [0, rows / 40], so that half the rows
    ///   lie off the screen; 300 rows, and 20,000 (past 4W, 65 rows and more a pixel column). Seeded lows and highs, v the
    ///   row's number; v NaN every 5th row, the low NaN every 7th.
    ///
    /// Steps:
    /// - Hit test 60 seeded cursors in X mode and in XY with a radius of 12 pixels.
    ///
    /// Expected:
    /// - X: a hit of two series (low end, high end) of a drawn row whose x pixel is as near the cursor's as the nearest drawn
    ///   row's, and no drawn row after it at the same x. XY: a hit where some drawn row lies within the radius (less 1e-3),
    ///   none where none does (more 1e-3), its distance the least.
    /// </remarks>
    [Theory]
    [InlineData(300)]
    [InlineData(20_000)]
    public void NumericErrorBars_MatchTheBruteForce(int rows)
    {
        var random = new Random(rows);
        var xs = Enumerable.Range(0, rows).Select(i => (double)(i / 2) / 10).ToArray();
        var lows = Enumerable.Range(0, rows).Select(i => i % 7 == 0 ? double.NaN : random.NextDouble() * 4).ToArray();
        var highs = lows.Select(l => (double.IsNaN(l) ? 2 : l) + 0.5 + (random.NextDouble() * 4)).ToArray();
        var values = Enumerable.Range(0, rows).Select(i => i % 5 == 0 ? double.NaN : i).ToArray();
        using var engine = Drawn(xs, lows, highs, values, categories: null, xDomain: (0, rows / 40.0));
        var drawn = Enumerable
            .Range(0, rows)
            .Where(i => !double.IsNaN(values[i]) && !double.IsNaN(lows[i]) && xs[i] <= rows / 40.0)
            .Select(i => (Row: i, X: Pixel(engine, xs[i], 0).X, Low: Pixel(engine, xs[i], lows[i]).Y, High: Pixel(engine, xs[i], highs[i]).Y))
            .ToArray();
        Check(engine, drawn, random);
    }

    /// <summary>
    /// Error bars over categories colored by a number answer the brute force over every row drawn, a bar a row in the middle
    /// of its band (Issue #810 Decisions 1 and 4); x is the category's number.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 600 rows over 4 categories (the row's number mod 4), seeded lows and highs, v the row's number, NaN every 5th row;
    ///   the low NaN every 7th.
    ///
    /// Steps:
    /// - Hit test 60 seeded cursors in X mode and in XY with a radius of 12 pixels.
    ///
    /// Expected:
    /// - As for a numeric x, each row's x pixel the middle of its category's band, the hit's x its category's number.
    /// </remarks>
    [Fact]
    public void CategoryErrorBars_MatchTheBruteForce()
    {
        const int Rows = 600;
        var random = new Random(3);
        var codes = Enumerable.Range(0, Rows).Select(i => i % 4).ToArray();
        var lows = Enumerable.Range(0, Rows).Select(i => i % 7 == 0 ? double.NaN : random.NextDouble() * 4).ToArray();
        var highs = lows.Select(l => (double.IsNaN(l) ? 2 : l) + 0.5 + (random.NextDouble() * 4)).ToArray();
        var values = Enumerable.Range(0, Rows).Select(i => i % 5 == 0 ? double.NaN : i).ToArray();
        using var engine = Drawn(null, lows, highs, values, codes, xDomain: null);
        var drawn = Enumerable
            .Range(0, Rows)
            .Where(i => !double.IsNaN(values[i]) && !double.IsNaN(lows[i]))
            .Select(i => (Row: i, X: Pixel(engine, codes[i] + 0.45, 0).X, Low: Pixel(engine, 0, lows[i]).Y, High: Pixel(engine, 0, highs[i]).Y))
            .ToArray();
        var hits = Check(engine, drawn, random);
        Assert.All(hits, h => Assert.Equal((double)codes[h.Row], h.X));
    }

    /// <summary>
    /// Bars colored by a number answer only the bars drawn (Issue #811): a bar whose color is NaN answers nothing, over a
    /// numeric x and over categories, in X mode and in XY.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Bars of y 5 at x 0 to 9, v the row's number, NaN in row 4; bars over 10 categories, the same.
    ///
    /// Steps:
    /// - Hit test in X mode and in XY with a radius of 2 pixels at the middle of row 4's bar, and of row 6's.
    ///
    /// Expected:
    /// - Row 4: X mode answers row 3 or row 5, the nearer drawn bars; XY answers nothing. Row 6: row 6 in both modes.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ColoredBars_AnswerOnlyTheBarsDrawn(bool categories)
    {
        using var y = Column.Wrap(Enumerable.Repeat(5.0, 10).ToArray());
        using var v = Column.Wrap(Enumerable.Range(0, 10).Select(i => i == 4 ? double.NaN : i).ToArray());
        var builder = DataTable.Create().Add("y", y).Add("v", v);
        builder = categories
            ? builder.Add("x", Column.Categorical([.. Enumerable.Range(0, 10).Select(i => $"k{i}")]))
            : builder.Add("x", Column.Uniform(0, 1, 10));
        var table = builder.Build();
        var bar = new BarLayerSpec
        {
            X = categories ? table.Cat("x").ToColumnRef() : table.Col<double>("x").ToColumnRef(),
            Y = table.Col<double>("y").ToColumnRef(),
            ColorBy = table.Col<double>("v").ToColumnRef(),
        };
        using var engine = Engine(
            new PlotSpec
            {
                Data = table,
                Layers = [bar],
                ScaleX = categories ? Scale.Band() : Scale.Linear().WithDomain(-1, 10),
                ScaleY = Scale.Linear().WithDomain(0, 10),
                ScaleColor = Scale.Sequential(scale: Scale.Linear().WithDomain(0, 9)),
            }
        );
        var shift = categories ? 0.45 : 0;
        var hits = new SeriesHit[2];
        var at4 = Pixel(engine, 4 + shift, 2.5);
        var x4 = hits[..engine.HitTest(at4, 0, HitMode.X, hits)];
        Assert.Contains(Assert.Single(x4).Row, (long[])[3, 5]);
        Assert.Equal(0, engine.HitTest(at4, 2, HitMode.XY, hits));
        var at6 = Pixel(engine, 6 + shift, 2.5);
        Assert.Equal(6, hits[..engine.HitTest(at6, 0, HitMode.X, hits)].ToArray().Single().Row);
        Assert.Equal(6, hits[..engine.HitTest(at6, 2, HitMode.XY, hits)].ToArray().Single().Row);
    }

    /// <summary>Hit tests 60 seeded cursors in both modes against the drawn bars' pixels, and returns the X mode's hits.</summary>
    private static List<SeriesHit> Check(PlotEngine engine, (int Row, float X, float Low, float High)[] drawn, Random random)
    {
        const float Radius = 12;
        const double Within = 1e-3;
        var hits = new SeriesHit[4];
        var answers = new List<SeriesHit>();
        for (var k = 0; k < 60; k++)
        {
            var cursor = Inside(engine, 0.02 + (random.NextDouble() * 0.96), random.NextDouble());

            // X: the nearest x of the drawn bars, the later row of an equal x.
            var found = hits[..engine.HitTest(cursor, 0, HitMode.X, hits)];
            Assert.Equal(2, found.Length);
            Assert.Equal((0, 1), (found[0].Series, found[1].Series));
            Assert.Equal(found[0].Row, found[1].Row);
            var hit = drawn.Single(d => d.Row == found[0].Row);
            var best = drawn.Min(d => Math.Abs(d.X - cursor.X));
            Assert.InRange(Math.Abs(hit.X - cursor.X), best - Within, best + Within);
            Assert.DoesNotContain(drawn, d => d.Row > hit.Row && d.X == hit.X);
            answers.Add(found[0]);

            // XY: the nearest bar or cap within the radius.
            var least = drawn.Min(d => Distance(cursor, d.X, d.Low, d.High));
            var count = engine.HitTest(cursor, Radius, HitMode.XY, hits);
            if (least > Radius + Within)
            {
                Assert.Equal(0, count);
            }
            else if (least < Radius - Within)
            {
                Assert.Equal(2, count);
                var near = drawn.Single(d => d.Row == hits[0].Row);
                Assert.InRange(Distance(cursor, near.X, near.Low, near.High), least - Within, least + Within);
                Assert.InRange(hits[0].Distance, least - Within, least + Within);
            }
        }

        return answers;
    }

    /// <summary>Returns the distance from a point to a bar from low to high at x and its two caps of half width 3.</summary>
    private static double Distance(Vector2 point, float x, float low, float high)
    {
        var bar = ToSegment(point, new Vector2(x, low), new Vector2(x, high));
        var lowCap = ToSegment(point, new Vector2(x - Cap, low), new Vector2(x + Cap, low));
        var highCap = ToSegment(point, new Vector2(x - Cap, high), new Vector2(x + Cap, high));
        return Math.Min(bar, Math.Min(lowCap, highCap));
    }

    private static double ToSegment(Vector2 p, Vector2 a, Vector2 b)
    {
        var (ab, ap) = (b - a, p - a);
        var t = ab.LengthSquared() > 0 ? Math.Clamp(Vector2.Dot(ap, ab) / ab.LengthSquared(), 0, 1) : 0;
        return Vector2.Distance(p, a + (ab * t));
    }

    private static PlotEngine Drawn(double[]? xs, double[] lows, double[] highs, double[] values, int[]? categories, (double, double)? xDomain)
    {
        var x = xs is null ? null : Column.Wrap(xs);
        var low = Column.Wrap(lows);
        var high = Column.Wrap(highs);
        var v = Column.Wrap(values);
        var builder = DataTable.Create().Add("lo", low).Add("hi", high).Add("v", v);
        builder = categories is null ? builder.Add("x", x!) : builder.Add("x", Column.Categorical([.. categories.Select(c => $"k{c}")]));
        var table = builder.Build();
        var bars = new ErrorBarLayerSpec
        {
            X = categories is null ? table.Col<double>("x").ToColumnRef() : table.Cat("x").ToColumnRef(),
            YMin = table.Col<double>("lo").ToColumnRef(),
            YMax = table.Col<double>("hi").ToColumnRef(),
            ColorBy = table.Col<double>("v").ToColumnRef(),
        };
        return Engine(
            new PlotSpec
            {
                Data = table,
                Layers = [bars],
                ScaleX = xDomain is var (from, to) ? Scale.Linear().WithDomain(from, to) : Scale.Band(),
                ScaleY = Scale.Linear().WithDomain(-1, 10),
                ScaleColor = Scale.Sequential(scale: Scale.Linear().WithDomain(0, values.Length)),
            }
        );
    }

    private static PlotEngine Engine(PlotSpec spec)
    {
        var engine = new PlotEngine(new NullBackend(), 640, 360) { WaitsForIndexes = true };
        engine.SetPlot(spec);
        engine.RenderFrame();
        return engine;
    }

    /// <summary>Returns a pixel inside the panel at fractions of its view's x and y ranges.</summary>
    private static Vector2 Inside(PlotEngine engine, double fx, double fy)
    {
        var view = (PanelView2D)engine.CurrentView(Panel);
        var x = view.X.LowValue + (fx * (view.X.HighValue - view.X.LowValue));
        var y = view.Y.LowValue + (fy * (view.Y.HighValue - view.Y.LowValue));
        return engine.ViewToPixel(Panel, ViewRange.FromValues(x, x), ViewRange.FromValues(y, y));
    }

    private static Vector2 Pixel(PlotEngine engine, double x, double y) =>
        engine.ViewToPixel(Panel, ViewRange.FromValues(x, x), ViewRange.FromValues(y, y));
}
