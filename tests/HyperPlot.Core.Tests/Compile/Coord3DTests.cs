using System.Numerics;
using HyperPlot.Interaction;
using HyperPlot.Rendering;
using HyperPlot.Testing;

namespace HyperPlot.Tests;

/// <summary>
/// The three-dimensional cartesian coordinate system (design §13.2 "行 K1", §10 row K1c, Issue #857): its spec, its checks,
/// where its points and lines land, and what each change does again. The pixels come from <see cref="CameraReference"/>.
/// </summary>
public sealed class Coord3DTests
{
    private const int Size = 100;
    private const int Most = 131_072;

    /// <summary><c>Coord.Cartesian3D</c> has the defaults of design §13.2, and a ratio out of range throws when it is drawn.</summary>
    /// <remarks>
    /// Preconditions:
    /// - Three points in three dimensions.
    ///
    /// Steps:
    /// - Read the coordinate system made with no camera and with one; draw with a side of the ratio at 0, below 0, infinite, and
    ///   NaN, on each axis.
    ///
    /// Expected:
    /// - The default camera and the ratio 1 : 1 : 1; the camera given. ArgumentException naming BoxRatio each time.
    /// </remarks>
    [Fact]
    public void Cartesian3D_Spec_DefaultsAndChecks()
    {
        var coord = Coord.Cartesian3D();
        Assert.Equal((Camera3D.Default, (1.0, 1.0, 1.0)), (coord.Camera, coord.BoxRatio));
        var camera = new Camera3D(1, 0.5, Projection3D.Perspective(1));
        Assert.Equal(camera, Coord.Cartesian3D(camera).Camera);

        using var f = new Fixture();
        using var plan = f.Plan();
        foreach (var bad in (double[])[0, -1, double.PositiveInfinity, double.NaN])
        {
            foreach (var ratio in ((double, double, double)[])[(bad, 1, 1), (1, bad, 1), (1, 1, bad)])
            {
                var error = Assert.Throws<ArgumentException>(() => plan.Render(f.Points with { Coord = coord with { BoxRatio = ratio } }));
                Assert.Contains("BoxRatio", error.Message, StringComparison.Ordinal);
            }
        }
    }

    /// <summary>The builder's point and line of three columns, and its z scale, reach the spec; bad references throw.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A table of x, y, and z, and another table.
    ///
    /// Steps:
    /// - Build a point and a line of three columns with a z scale; give each a default z, and a z of the other table; a null z
    ///   scale; and each call after Build.
    ///
    /// Expected:
    /// - The layers' X, Y, and Z are the columns, and ScaleZ is the scale. ArgumentException naming z; ArgumentNullException;
    ///   InvalidOperationException. A layer of two columns has a null Z.
    /// </remarks>
    [Fact]
    public void Builder_ThreeColumns_FillZ()
    {
        using var f = new Fixture();
        using var other = new Fixture();
        var t = f.Table;
        var (x, y, z) = (t.Col<double>("x"), t.Col<double>("y"), t.Col<double>("z"));
        var scale = Scale.Log();
        var builder = Plot.Create(t).Point(x, y, z, p => p.Size(9)).Line(x, y, z, l => l.Width(3)).Point(x, y).Line(x, y).ScaleZ(scale);
        var spec = builder.Build();
        var (point, line) = ((PointLayerSpec)spec.Layers[0], (LineLayerSpec)spec.Layers[1]);
        Assert.Equal<ColumnRef?>([x, y, z], [point.X, point.Y, point.Z]);
        Assert.Equal<ColumnRef?>([x, y, z], [line.X, line.Y, line.Z]);
        Assert.Equal((9f, 3f), (point.Size, line.Style.Width));
        Assert.Null(((PointLayerSpec)spec.Layers[2]).Z);
        Assert.Null(((LineLayerSpec)spec.Layers[3]).Z);
        Assert.Same(scale, spec.ScaleZ);

        foreach (var bad in (ColumnRef<double>[])[default, other.Table.Col<double>("z")])
        {
            Assert.Equal("z", Assert.Throws<ArgumentException>(() => Plot.Create(t).Point(x, y, bad)).ParamName);
            Assert.Equal("z", Assert.Throws<ArgumentException>(() => Plot.Create(t).Line(x, y, bad)).ParamName);
        }

        _ = Assert.Throws<ArgumentNullException>(() => Plot.Create(t).ScaleZ(null!));
        _ = Assert.Throws<InvalidOperationException>(() => builder.Point(x, y, z));
        _ = Assert.Throws<InvalidOperationException>(() => builder.Line(x, y, z));
        _ = Assert.Throws<InvalidOperationException>(() => builder.ScaleZ(scale));
    }

    /// <summary>What does not go with three dimensions, and z without them, is refused before anything is drawn, with its reason.</summary>
    /// <remarks>
    /// Preconditions:
    /// - A plot of three points that draws.
    ///
    /// Steps:
    /// - Draw it with one member changed at a time: z in two dimensions; a layer of another kind, one without z, one on a
    ///   secondary scale, one with a position, a stat, or a density; a secondary scale; a side; a secondary axis; an
    ///   annotation; and scales that do not go with their columns.
    ///
    /// Expected:
    /// - ArgumentException each time, whose message has the words that name the reason; the plot itself draws again after them.
    /// </remarks>
    [Fact]
    public void Check_WhatDoesNotGoTogether_IsRefused()
    {
        using var f = new Fixture();
        var t = f.Table;
        var good = f.Points;
        var point = (PointLayerSpec)good.Layers[0];
        var line = new LineLayerSpec
        {
            X = point.X,
            Y = point.Y,
            Z = point.Z,
        };
        using var plan = f.Plan();
        _ = plan.Render(good);

        foreach (var flat in (CoordSpec[])[Coord.Cartesian(), Coord.Cartesian(flip: true), Coord.Polar()])
        {
            Check(good with { Coord = flat, ScaleZ = Scale.Linear() }, "ScaleZ");
            Check(good with { Coord = flat }, "Layer 0 has a Z");
            Check(good with { Coord = flat, Layers = [line] }, "Layer 0 has a Z");
        }

        Check(good with { Layers = [point, point with { Z = null }] }, "Layer 1 has no Z");
        Check(good with { Layers = [line with { Z = null }] }, "Layer 0 has no Z");
        Check(good with { Layers = [new StepLayerSpec { X = point.X, Y = point.Y }] }, "StepLayerSpec");
        Check(good with { Layers = [new CustomLayerSpec(new Nothing())] }, "CustomLayerSpec");
        Check(good with { Layers = [point with { SecondaryX = true }] }, "secondary scale");
        Check(good with { Layers = [point with { SecondaryY = true }] }, "secondary scale");
        Check(good with { Layers = [line with { Position = Position.Stack }] }, "Stack position");
        Check(good with { Layers = [line with { Stat = Stat.Smooth(5) }] }, "Stat");
        Check(good with { Layers = [point with { Draw = PointDraw.Density }] }, "density");
        Check(good with { ScaleX2 = Scale.Linear() }, "ScaleX2");
        Check(good with { ScaleY2 = Scale.Linear() }, "ScaleY2");
        Check(good with { ScaleX = Scale.Linear() with { Side = AxisSide.Top } }, "ScaleX has a side");
        Check(good with { ScaleY = Scale.Linear() with { Side = AxisSide.Right } }, "ScaleY has a side");
        Check(good with { ScaleZ = Scale.Linear() with { Side = AxisSide.Right } }, "ScaleZ has a side");
        var corner = new AnnotationPoint(AnnotationValue.Data(1), AnnotationValue.Data(4));
        Check(good with { Annotations = [Annotation.Text(corner, "a")] }, "annotations");

        // Scales against columns, on each axis.
        var category = t.Cat("c").ToColumnRef();
        Check(good with { Layers = [point with { X = category }] }, "x column \"c\"");
        Check(good with { Layers = [point with { Y = category }] }, "y column \"c\"");
        Check(good with { Layers = [point with { Z = category }] }, "z column \"c\"");
        Check(good with { ScaleX = Scale.Band() }, "ScaleX is a band scale");
        Check(good with { ScaleY = Scale.Band() }, "ScaleY is a band scale");
        Check(good with { ScaleZ = Scale.Band() }, "ScaleZ is a band scale");
        Check(good with { ScaleZ = Scale.Time(TimeUnit.Seconds) }, "ScaleZ is a time scale");
        var other = t.Cat("d").ToColumnRef();
        Check(good with { ScaleZ = Scale.Band(), Layers = [point with { Z = category }, point with { Z = other }] }, "other categories");
        Check(good with { Layers = [point with { Z = default(ColumnRef) }] }, "z channel");

        _ = plan.Render(good with { });

        void Check(PlotSpec spec, string reason)
        {
            var error = Assert.ThrowsAny<ArgumentException>(() => plan.Render(spec));
            Assert.Contains(reason, error.Message, StringComparison.Ordinal);
        }
    }

    /// <summary>A layer of 131,072 rows draws, and one row more is refused, naming the row of the roadmap that draws it.</summary>
    /// <remarks>
    /// Preconditions:
    /// - Uniform columns of 131,072 and of 131,073 rows.
    ///
    /// Steps:
    /// - Draw a point and a line over each.
    ///
    /// Expected:
    /// - The first draw 131,072 markers and 131,071 segments. The others throw ArgumentException with the rows, and K2 for the
    ///   points and K3 for the line.
    /// </remarks>
    [Fact]
    public void Rows_PastTheSmallPath_AreRefused()
    {
        foreach (var rows in (int[])[Most, Most + 1])
        {
            var table = DataTable.Create().Add("x", Column.Uniform(0, 1, rows)).Build();
            var x = table.Col<double>("x");
            var spec = Plot.Create(table).Point(x, x, x).Coord(Coord.Cartesian3D()).Theme(TestPlans.Bare).Build();
            var line = Plot.Create(table).Line(x, x, x).Coord(Coord.Cartesian3D()).Theme(TestPlans.Bare).Build();
            using var pool = new PlotWorkerPool(1);
            using var plan = TestPlans.Create(pool, Size, Size);
            if (rows == Most)
            {
                Assert.Equal(Most, plan.Render(spec).Markers3D.Length);
                Assert.Equal(Most - 1, plan.Render(line).Segments3D.Length);
                continue;
            }

            var refused = Assert.Throws<ArgumentException>(() => plan.Render(spec)).Message;
            Assert.Contains("131073", refused, StringComparison.Ordinal);
            Assert.Contains("K2", refused, StringComparison.Ordinal);
            Assert.Contains("K3", Assert.Throws<ArgumentException>(() => plan.Render(line)).Message, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Every point lands where the camera's formula puts its share of the three domains, whatever the scale of each axis: with
    /// far domains, reversed, logarithmic, over categories, and in a box of another ratio.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A 160 × 100 target without guides; 5 points on each of the cases below, their shares written by hand.
    ///
    /// Steps:
    /// - Record each case from three cameras; take each marker's center through its call's matrix.
    /// - Project the box coordinates (2 · share − 1) · half side with <see cref="CameraReference"/>.
    ///
    /// Expected:
    /// - Each pixel is within 0.01 of the reference's and each depth within 1e-5, and every point is there in its order.
    /// </remarks>
    [Fact]
    public void Points_LandWhereTheReferencePutsThem()
    {
        const int Width = 160;
        double[] shares = [0, 0.25, 0.5, 0.875, 1];
        double[] mirrored = [1, 0.75, 0.5, 0.125, 0];
        using var linear = Column.Wrap(shares.Select(s => 10 + (s * 8)).ToArray());
        using var far = Column.Wrap(shares.Select(s => 1_700_000_000_000L + (long)(s * 8)).ToArray());
        using var powers = Column.Wrap(shares.Select(s => Math.Pow(10, s * 4)).ToArray());
        var table = DataTable
            .Create()
            .Add("linear", linear)
            .Add("far", far)
            .Add("powers", powers)
            .Add("c", Column.Categorical(["a", "b", "c", "d", "a"]))
            .Build();
        ColumnRef a = table.Col<double>("linear");
        ColumnRef b = table.Col<long>("far");
        ColumnRef p = table.Col<double>("powers");
        var c = table.Cat("c").ToColumnRef();
        var plain = Scale.Linear().WithDomain(10, 18);
        var log = Scale.Log().WithDomain(1, 10_000);
        var time = Scale.Time(TimeUnit.Milliseconds).WithDomain(1_700_000_000_000, 1_700_000_000_008);

        // Bands without padding: the middles of quarters.
        var band = Scale.Band() with { PaddingInner = 0, PaddingOuter = 0 };
        double[] bands = [0.125, 0.375, 0.625, 0.875, 0.125];
        double[] back = [0.875, 0.625, 0.375, 0.125, 0.875];
        var cases = new (ColumnRef[] Columns, ScaleSpec[] Scales, double[][] Shares, (double X, double Y, double Z) Ratio)[]
        {
            ([a, b, p], [plain, time, log], [shares, shares, shares], (1, 1, 1)),
            ([p, a, b], [log, plain with { Reverse = true }, time], [shares, mirrored, shares], (1, 2, 0.5)),
            ([b, p, a], [time, log, plain with { Reverse = true }], [shares, shares, mirrored], (3, 1, 1)),
            ([c, a, a], [band, plain, plain], [bands, shares, shares], (1, 1, 1)),
            ([a, c, a], [plain, band, plain], [shares, bands, shares], (1, 1, 1)),
            ([a, a, c], [plain, plain, band], [shares, shares, bands], (1, 1, 1)),
            ([c, c, c], [band with { Reverse = true }, band, band with { Reverse = true }], [back, bands, back], (1, 1, 1)),
        };
        using var pool = new PlotWorkerPool(1);
        using var plan = TestPlans.Create(pool, Width, Size);
        foreach (var (columns, scales, places, ratio) in cases)
        {
            var norm = Math.Sqrt(3 / ((ratio.X * ratio.X) + (ratio.Y * ratio.Y) + (ratio.Z * ratio.Z)));
            double[] half = [ratio.X * norm, ratio.Y * norm, ratio.Z * norm];
            foreach (var camera in Cameras())
            {
                var list = plan.Render(
                    new PlotSpec
                    {
                        Data = table,
                        Theme = TestPlans.Bare,
                        Layers =
                        [
                            new PointLayerSpec
                            {
                                X = columns[0],
                                Y = columns[1],
                                Z = columns[2],
                            },
                        ],
                        ScaleX = scales[0],
                        ScaleY = scales[1],
                        ScaleZ = scales[2],
                        Coord = Coord.Cartesian3D(camera) with { BoxRatio = ratio },
                    }
                );
                Assert.Equal(shares.Length, list.Markers3D.Length);
                for (var i = 0; i < shares.Length; i++)
                {
                    decimal[] box = [.. Enumerable.Range(0, 3).Select(axis => (decimal)(((2 * places[axis][i]) - 1) * half[axis]))];
                    var expected = CameraReference.Project(camera, Width, Size, box);
                    var actual = Pixel(list, i);
                    Assert.Equal((double)expected.X, actual.X, 0.01);
                    Assert.Equal((double)expected.Y, actual.Y, 0.01);
                    Assert.Equal((double)expected.Depth, actual.Z, 1e-5);
                }
            }
        }
    }

    /// <summary>
    /// A domain a millionth wide, whose low end has a fraction, keeps its pixels (requirement R-6): the positions go out from the
    /// low end, not from a whole number.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Points at the shares 0, 0.3, and 1 of the domain [0.5, 0.5 + 1e-6] on every axis, on a 1,920 × 1,920 target.
    ///
    /// Steps:
    /// - Record them; take each center through its call's matrix in float; project the shares with <see cref="CameraReference"/>.
    ///
    /// Expected:
    /// - Each pixel is within 0.01 of the reference's.
    /// </remarks>
    [Fact]
    public void Points_DeepDomain_KeepTheirPixels()
    {
        const int Side = 1920;
        const double Span = 1e-6;
        double[] shares = [0, 0.3, 1];
        using var x = Column.Wrap(shares.Select(s => 0.5 + (s * Span)).ToArray());
        var table = DataTable.Create().Add("x", x).Build();
        var c = table.Col<double>("x");
        var domain = Scale.Linear().WithDomain(0.5, 0.5 + Span);
        var spec = Plot.Create(table).Point(c, c, c).ScaleX(domain).ScaleY(domain).ScaleZ(domain).Theme(TestPlans.Bare).Build();
        using var pool = new PlotWorkerPool(1);
        using var plan = TestPlans.Create(pool, Side, Side);
        foreach (var camera in Cameras())
        {
            var list = plan.Render(spec with { Coord = Coord.Cartesian3D(camera) });
            Assert.Equal(3, list.Markers3D.Length);
            for (var i = 0; i < shares.Length; i++)
            {
                // The share that the double in the column stands for.
                var place = (decimal)(((2 * ((0.5 + (shares[i] * Span)) - 0.5)) / ((0.5 + Span) - 0.5)) - 1);
                var expected = CameraReference.Project(camera, Side, Side, [place, place, place]);
                var actual = Pixel(list, i);
                Assert.Equal((double)expected.X, actual.X, 0.01);
                Assert.Equal((double)expected.Y, actual.Y, 0.01);
            }
        }
    }

    /// <summary>
    /// A line joins its rows in their order, though x goes back, is cut where it crosses the box, and breaks at a missing
    /// value; with Clamp the values outside lie on the faces and nothing is cut.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Domains [0, 1] on a target without guides; the rows (0.5, 0.5, 0.5), (0.25, 0.5, 0.5), (0.25, 0.5, 2.5), a z that is
    ///   NaN or an infinity,
    ///   (0.75, 0.5, 0.5), and (0.75, 0.75, 1.5).
    ///
    /// Steps:
    /// - Draw the line; draw it with Clamp on z.
    ///
    /// Expected:
    /// - Three segments: row 0 to 1, row 1 to the top face, and row 4 to the top face, their pixels the reference's within
    ///   0.01. The last one leaves the box half way, at y 0.625; with Clamp it ends at the row's own y, 0.75.
    /// </remarks>
    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Line_CutAtTheBox_AndBrokenAtNoNumber(double missing)
    {
        double[] xs = [0.5, 0.25, 0.25, 0.5, 0.75, 0.75];
        double[] ys = [0.5, 0.5, 0.5, 0.5, 0.5, 0.75];
        double[] zs = [0.5, 0.5, 2.5, missing, 0.5, 1.5];
        using var x = Column.Wrap(xs);
        using var y = Column.Wrap(ys);
        using var z = Column.Wrap(zs);
        var table = DataTable.Create().Add("x", x).Add("y", y).Add("z", z).Build();
        var unit = Scale.Linear().WithDomain(0, 1);
        var camera = Camera3D.Default;
        var spec = Plot.Create(table)
            .Line(table.Col<double>("x"), table.Col<double>("y"), table.Col<double>("z"))
            .ScaleX(unit)
            .ScaleY(unit)
            .Coord(Coord.Cartesian3D(camera))
            .Theme(TestPlans.Bare)
            .Build();
        using var pool = new PlotWorkerPool(1);
        using var plan = TestPlans.Create(pool, Size, Size);
        foreach (var clamp in (bool[])[false, true])
        {
            var segments = plan.Render(spec with { ScaleZ = unit with { Clamp = clamp } }).Segments3D.ToArray();
            Assert.Equal(3, segments.Length);
            Near((0.5, 0.5, 0.5), segments[0].Start);
            Near((0.25, 0.5, 0.5), segments[0].End);
            Near((0.25, 0.5, 0.5), segments[1].Start);
            Near((0.25, 0.5, 1), segments[1].End);
            Near((0.75, 0.5, 0.5), segments[2].Start);
            Near((0.75, clamp ? 0.75 : 0.625, 1), segments[2].End);
        }

        void Near((double X, double Y, double Z) share, Vector3 pixel)
        {
            decimal[] box = [(decimal)((2 * share.X) - 1), (decimal)((2 * share.Y) - 1), (decimal)((2 * share.Z) - 1)];
            var place = CameraReference.Project(camera, Size, Size, box);
            Assert.Equal((double)place.X, pixel.X, 0.01);
            Assert.Equal((double)place.Y, pixel.Y, 0.01);
        }
    }

    /// <summary>
    /// A point outside the box, with a NaN, a missing color or size, or a missing shape draws nothing, and the others keep their
    /// own color, size, and shape.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 8 points in a domain of [0, 7] with z 1 but for: row 1 outside, row 2 NaN. Row 3 has a NaN color value, row 4 a NaN
    ///   size, and row 5 no shape category. Sizes over [0, 7] by the row, shapes of two categories in turn.
    ///
    /// Steps:
    /// - Draw them plain; then by color, size, and shape; and by the same looks in two dimensions over the same x and y.
    ///
    /// Expected:
    /// - Plain: rows 0, 3, 4, 5, 6, and 7. By looks: rows 0, 6, and 7, each with the color, the size, and the shape that the same
    ///   point has in two dimensions.
    /// </remarks>
    [Fact]
    public void Looks_FollowTheRowsThatStay()
    {
        double[] rows = [0, 1, 2, 3, 4, 5, 6, 7];
        double[] heights = [1, 9, double.NaN, 1, 1, 1, 1, 1];
        using var x = Column.Wrap(rows);
        using var z = Column.Wrap(heights);
        using var heat = Column.Wrap(rows.Select(r => r == 3 ? double.NaN : r).ToArray());
        using var weight = Column.Wrap(rows.Select(r => r == 4 ? double.NaN : r).ToArray());
        var table = DataTable
            .Create()
            .Add("x", x)
            .Add("z", z)
            .Add("heat", heat)
            .Add("weight", weight)
            .Add("kind", Column.Categorical(["a", "b", "a", "b", "a", null, "a", "b"]))
            .Build();
        var layer = new PointLayerSpec
        {
            X = table.Col<double>("x"),
            Y = table.Col<double>("x"),
            Z = table.Col<double>("z"),
        };
        var looks = layer with
        {
            ColorBy = table.Col<double>("heat"),
            SizeBy = table.Col<double>("weight"),
            ShapeBy = table.Cat("kind").ToColumnRef(),
            Opacity = 0.5,
        };
        var domain = Scale.Linear().WithDomain(0, 7);
        var spec = new PlotSpec
        {
            Data = table,
            Theme = TestPlans.Bare,
            Layers = [layer],
            ScaleX = domain,
            ScaleY = domain,
            ScaleZ = domain,
            Coord = Coord.Cartesian3D(),
        };
        using var pool = new PlotWorkerPool(1);
        using var plan = TestPlans.Create(pool, Size, Size);
        Assert.Equal("0 3 4 5 6 7", Rows(plan.Render(spec)));

        var list = plan.Render(spec with { Layers = [looks] });
        Assert.Equal("0 6 7", Rows(list));
        var marks = list.Markers3D.ToArray();
        var colors = marks.Select(m => m.Color).ToArray();
        Assert.Equal(3, colors.Distinct().Count());

        // Rows 3, 4, and 5 are left out of two dimensions too: rows 0, 1, 2, 6, and 7 stay, before the legend's marks.
        using var flatPlan = TestPlans.Create(pool, Size, Size);
        var flat = flatPlan.Render(spec with { Layers = [looks with { Z = null }], ScaleZ = null, Coord = Coord.Cartesian() }).Markers.ToArray();
        foreach (var (mark, same) in marks.Zip([flat[0], flat[3], flat[4]]))
        {
            Assert.Equal((same.Size, same.Kind), (mark.Size, mark.Kind));
            var packed = new Vector4(mark.Color & 0xFF, (mark.Color >> 8) & 0xFF, (mark.Color >> 16) & 0xFF, mark.Color >> 24) / 255;
            Assert.True(Vector4.Distance(packed, same.Color) < 0.01f, $"{packed} against {same.Color}");
        }

        static string Rows(RenderList list) => string.Join(' ', list.Markers3D.ToArray().Select(m => (int)Math.Round(m.Center.X)));
    }

    /// <summary>
    /// A change of kind, ratio, or z mapping lays out and extracts; a camera or a z title lays out and records; the same values
    /// do nothing (design §4.8). The camera leaves the ticks as they are.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The fixture's points on a 400 × 300 target with axes, drawn once.
    ///
    /// Steps:
    /// - Draw a new node of the same values; another camera; another ratio; a z domain; a z title; another z column.
    ///
    /// Expected:
    /// - (layouts, extractions, recordings): (0, 0, 0), then (1, 0, 1) for the camera and the title and (1, 1, 1) for the
    ///   others. After the camera's turn the ticks of the three axes are those before it.
    /// </remarks>
    [Fact]
    public void Diff_StagesByMember()
    {
        using var f = new Fixture();
        using var pool = new PlotWorkerPool(1);
        using var plan = TestPlans.Create(pool, 400, 300);
        var spec = f.Points with { Theme = Theme.Light };
        _ = plan.Render(spec);
        var before = Ticks();
        Assert.All(before, ticks => Assert.True(ticks.Length > 1));

        Assert.Equal((0, 0, 0), Counts(spec with { Coord = Coord.Cartesian3D() }));
        spec = spec with { Coord = Coord.Cartesian3D(new Camera3D(2, -1, default)) };
        Assert.Equal((1, 0, 1), Counts(spec));
        Assert.Equal(before, Ticks());
        spec = spec with { Coord = Coord.Cartesian3D(new Camera3D(2, -1, default)) with { BoxRatio = (1, 1, 2) } };
        Assert.Equal((1, 1, 1), Counts(spec));
        spec = spec with { ScaleZ = Scale.Linear().WithDomain(0, 50) };
        Assert.Equal((1, 1, 1), Counts(spec));
        spec = spec with { ScaleZ = Scale.Linear().WithDomain(0, 50).WithTitle("z") };
        Assert.Equal((1, 0, 1), Counts(spec));
        var point = (PointLayerSpec)spec.Layers[0];
        Assert.Equal((1, 1, 1), Counts(spec with { Layers = [point with { Z = point.X }] }));

        (int, int, int) Counts(PlotSpec next)
        {
            var (layouts, extractions, recordings) = (plan.Layouts, plan.Extractions, plan.Recordings);
            _ = plan.Render(next);
            return (plan.Layouts - layouts, plan.Extractions - extractions, plan.Recordings - recordings);
        }

        string[][] Ticks()
        {
            var panel = plan.Guides.PanelAt(0);
            return [panel.X.TickLabels.ToArray(), panel.Y.TickLabels.ToArray(), panel.Z.TickLabels.ToArray()];
        }
    }

    /// <summary>A learned z covers every layer's z, and the values of no other axis.</summary>
    /// <remarks>
    /// Preconditions:
    /// - Points of z 5 to 20 and a line of z −30 to 1, whose x and y lie elsewhere; no guides. The layers plain, and both
    ///   colored by a category, which splits them into parts.
    ///
    /// Steps:
    /// - Draw each and read the panel's domains.
    ///
    /// Expected:
    /// - z is [−30, 20], x [0, 2], and y [100, 102].
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Learn_Z_FromEveryLayer(bool split)
    {
        using var x = Column.Wrap(new double[] { 0, 1, 2 });
        using var y = Column.Wrap(new double[] { 100, 101, 102 });
        using var high = Column.Wrap(new double[] { 5, 20, 7 });
        using var low = Column.Wrap(new double[] { 1, -30, 0 });
        var t = DataTable.Create().Add("x", x).Add("y", y).Add("high", high).Add("low", low).Add("c", Column.Categorical(["a", "b", "a"])).Build();
        var spec = Plot.Create(t)
            .Point(t.Col<double>("x"), t.Col<double>("y"), t.Col<double>("high"), p => _ = split ? p.ColorBy(t.Cat("c")) : p)
            .Line(t.Col<double>("x"), t.Col<double>("y"), t.Col<double>("low"), l => _ = split ? l.ColorBy(t.Cat("c")) : l)
            .Coord(Coord.Cartesian3D())
            .Theme(TestPlans.Bare)
            .Build();
        using var pool = new PlotWorkerPool(1);
        using var plan = TestPlans.Create(pool, Size, Size);
        _ = plan.Render(spec);
        var panel = plan.Panels[0];
        Assert.Equal((0, 2), GeomTesting.Ends(panel.X));
        Assert.Equal((100, 102), GeomTesting.Ends(panel.Y));
        Assert.Equal((-30, 20), GeomTesting.Ends(panel.Z));
    }

    /// <summary>
    /// A facet's panels share or learn their domains by its scales, z only when every scale is free, and share the camera
    /// (Issue #509 Decision 39); each panel draws its own rows.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Points and a line over the same rows in two panels: x in [0, 1] and [2, 3], y in [10, 11] and [12, 13], z in [20, 21] and [22, 23]; the rows in turn; a theme
    ///   without guides.
    ///
    /// Steps:
    /// - Draw a wrap with each of the four scales; read each panel's domains, markers, and box.
    ///
    /// Expected:
    /// - A shared axis is [0, 3], [10, 13], or [20, 23] on both; a free one the panel's own. FreeX and FreeY share z. Two
    ///   markers a panel, and a segment that joins them; both boxes have the one camera and the same size, side by side.
    /// </remarks>
    [Theory]
    [InlineData(FacetScales.Fixed, false, false, false)]
    [InlineData(FacetScales.FreeX, true, false, false)]
    [InlineData(FacetScales.FreeY, false, true, false)]
    [InlineData(FacetScales.Free, true, true, true)]
    public void Facet_DomainsByScales(FacetScales scales, bool freeX, bool freeY, bool freeZ)
    {
        using var x = Column.Wrap(new double[] { 0, 2, 1, 3 });
        using var y = Column.Wrap(new double[] { 10, 12, 11, 13 });
        using var z = Column.Wrap(new double[] { 20, 22, 21, 23 });
        var t = DataTable.Create().Add("x", x).Add("y", y).Add("z", z).Add("p", Column.Categorical(["a", "b", "a", "b"])).Build();
        var camera = new Camera3D(0.3, 0.2, default);
        var spec = Plot.Create(t)
            .Point(t.Col<double>("x"), t.Col<double>("y"), t.Col<double>("z"))
            .Line(t.Col<double>("x"), t.Col<double>("y"), t.Col<double>("z"))
            .FacetWrap(t.Cat("p"), scales: scales)
            .Coord(Coord.Cartesian3D(camera))
            .Theme(TestPlans.Bare)
            .Build();
        using var pool = new PlotWorkerPool(1);
        using var plan = TestPlans.Create(pool, 600, 300);
        var list = plan.Render(spec);
        Assert.Equal(2, list.Segments3D.Length);
        Assert.Equal([2, 2], list.Marker3DCalls.ToArray().Select(c => c.Count));
        for (var p = 0; p < 2; p++)
        {
            var panel = plan.Panels[p];
            Assert.Equal(Range(0, freeX, p), GeomTesting.Ends(panel.X));
            Assert.Equal(Range(10, freeY, p), GeomTesting.Ends(panel.Y));
            Assert.Equal(Range(20, freeZ, p), GeomTesting.Ends(panel.Z));
            Assert.Equal(camera, plan.Guides.PanelAt(p).Box!.Value.Camera);
            var segment = list.Segments3D[p];
            foreach (var (end, marker) in ((Vector3, int)[])[(segment.Start, 2 * p), ((Vector3)segment.End, (2 * p) + 1)])
            {
                var at = Pixel(list, marker);
                Assert.Equal(at.X, end.X, 0.01);
                Assert.Equal(at.Y, end.Y, 0.01);
            }
        }

        var (one, other) = (plan.Guides.PanelAt(0).Box!.Value, plan.Guides.PanelAt(1).Box!.Value);
        Assert.Equal((one.Width, one.Height, one.Top), (other.Width, other.Height, other.Top));
        Assert.True(other.Left >= one.Left + one.Width);

        static (double, double) Range(double start, bool free, int panel) =>
            free ? (start + (2 * panel), start + (2 * panel) + 1) : (start, start + 3);
    }

    /// <summary>
    /// A steady frame, a turned camera, and new nodes of the same values allocate nothing (requirement NF-3), on every path a
    /// layer in three dimensions takes.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - An engine at 640 × 480 whose text backend records nothing; points with looks and plain, a dashed line cut at the box, a
    ///   solid line long enough for the workers, a log z, and titles. Five cameras, and the same specs made again.
    ///
    /// Steps:
    /// - Draw every spec three times, collect, and count the bytes of drawing them all again.
    ///
    /// Expected:
    /// - 0 bytes.
    /// </remarks>
    [Fact]
    public void Frames_Turned_AllocateNothing()
    {
        const int Rows = LineJobs3D.LeastRows + 1000;
        var random = new Random(5);
        using var x = Column.Wrap(Enumerable.Range(0, Rows).Select(_ => random.NextDouble() * 10).ToArray());
        using var y = Column.Wrap(Enumerable.Range(0, Rows).Select(_ => (float)random.NextDouble() * 10).ToArray());
        using var z = Column.Wrap(Enumerable.Range(0, Rows).Select(_ => 1 + (random.NextDouble() * 1000)).ToArray());
        string[] kinds = ["a", "b", "c"];
        var kind = Column.Categorical([.. Enumerable.Range(0, Rows).Select(i => (string?)kinds[i % 3])]);
        var t = DataTable.Create().Add("x", x).Add("y", y).Add("z", z).Add("k", kind).Build();
        var (cx, cy, cz) = (t.Col<double>("x"), t.Col<float>("y"), t.Col<double>("z"));
        PlotSpec Make(int turn) =>
            Plot.Create(t)
                .Point(cx, cy, cz, p => p.ColorBy(t.Cat("k")).ShapeBy(t.Cat("k")).SizeBy(cx))
                .Point(cx, cy, cz)
                .Line(cx, cy, cz, l => l.Dash(new LineDash(6, 3)).Label("path"))
                .Line(cx, cy, cz, l => l.Width(1).Label("solid"))
                .ScaleX(Scale.Linear().WithDomain(2, 8).WithTitle("x"))
                .ScaleZ(Scale.Log().WithTitle("z"))
                .Coord(Coord.Cartesian3D(new Camera3D(turn, (turn * 0.5) - 1, Projection3D.Perspective(0.5))))
                .Build();
        PlotSpec[] specs = [.. Enumerable.Range(0, 5).Select(Make), .. Enumerable.Range(0, 5).Select(Make)];
        using var engine = new PlotEngine(new NullBackend(), 640, 480) { WaitsForIndexes = true };
        PerformanceAssert.DoesNotAllocate(
            () =>
            {
                foreach (var spec in specs)
                {
                    engine.SetPlot(spec);
                    engine.RenderFrame();
                }
            },
            warmUps: 3
        );
    }

    private static Camera3D[] Cameras() =>
        [Camera3D.Default, new Camera3D(2.5, -0.7, default), new Camera3D(-0.4, 1.2, Projection3D.Perspective(1.5))];

    /// <summary>Takes a marker's center through its call's matrix: the pixel in x and y and the depth in z.</summary>
    private static Vector3 Pixel(RenderList list, int marker)
    {
        var m = Assert.Single(list.Marker3DCalls.ToArray(), c => marker >= c.Start && marker < c.Start + c.Count).Transform;
        var p = new Vector4(list.Markers3D[marker].Center, 1);
        return new Vector3(Row(0), Row(1), Row(2)) / Row(3);

        float Row(int r) => Vector4.Dot(new Vector4(m[r, 0], m[r, 1], m[r, 2], m[r, 3]), p);
    }

    private sealed class Nothing : IGeom
    {
        public void Learn(GeomRanges ranges) { }

        public void Record(GeomFrame frame, RenderList list) { }
    }

    /// <summary>Three points of three columns, and two columns of categories in different orders.</summary>
    private sealed class Fixture : IDisposable
    {
        private readonly Column<double> _x = Column.Wrap(new double[] { 1, 2, 3 });
        private readonly Column<double> _y = Column.Wrap(new double[] { 4, 6, 5 });
        private readonly Column<double> _z = Column.Wrap(new double[] { 10, 30, 20 });
        private readonly PlotWorkerPool _pool = new(1);

        public Fixture()
        {
            Table = DataTable
                .Create()
                .Add("x", _x)
                .Add("y", _y)
                .Add("z", _z)
                .Add("c", Column.Categorical(["a", "b", "c"]))
                .Add("d", Column.Categorical(["e", "b", "a"]))
                .Build();
            Points = Plot.Create(Table)
                .Point(Table.Col<double>("x"), Table.Col<double>("y"), Table.Col<double>("z"))
                .Coord(Coord.Cartesian3D())
                .Theme(TestPlans.Bare)
                .Build();
        }

        public DataTable Table { get; }

        public PlotSpec Points { get; }

        public PlotPlan Plan() => TestPlans.Create(_pool, Size, Size);

        public void Dispose()
        {
            _x.Dispose();
            _y.Dispose();
            _z.Dispose();
            _pool.Dispose();
        }
    }
}
