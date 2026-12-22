using System.Numerics;
using static HyperPlot.Rendering.D3D11.Tests.ElementLineReference;

namespace HyperPlot.Rendering.D3D11.Tests;

/// <summary>
/// The lines of their own colors on WARP against the CPU reference that draws each element alone in record order (design
/// §5.3 "線分ごとの色", §10 row R3e4): each channel within 1 where one element covers the pixel, 2 where two do, and 4 where
/// three or more do. Windows only.
/// </summary>
public sealed class ElementLineTests
{
    private const int Size = 96;
    private static readonly Color Background = new(250, 245, 235, 255);
    private static readonly Color[] Palette = [new(200, 30, 30, 255), new(20, 120, 200, 255), new(30, 160, 60, 255), new(230, 160, 20, 255)];

    public static TheoryData<float, byte> WidthsAndAlphas =>
        new()
        {
            { 1, 255 },
            { 1, 128 },
            { 3, 255 },
            { 3, 128 },
        };

    public static TheoryData<int> Styles => [0, 1, 2, 3, 4, 5];

    /// <summary>
    /// Rules, segments, and error bars of different colors that cross and touch match the reference in record order, and
    /// not the reference in the reverse order; an error bar's line and caps are composited once at their seams.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A 96 × 96 target; a call of 4 rules (two vertical, two horizontal, crossing and touching), one of 4 slanted segments
    ///   that cross, and one of 4 error bars with caps that overlap; widths 1 and 3, opaque and half-transparent.
    ///
    /// Steps:
    /// - Draw each call alone; read back.
    ///
    /// Expected:
    /// - Within the reference's tolerance of the record order's reference, and outside it of the reverse order's.
    /// </remarks>
    [Theory]
    [MemberData(nameof(WidthsAndAlphas))]
    public void Overlaps_MatchTheReferenceInRecordOrder(float width, byte alpha)
    {
        var style = new LineStyle(default, width);
        Check(Rules(), 1, false, style, alpha, reversedDiffers: true);
        Check(Segments(), 1, false, style, alpha, reversedDiffers: true);
        Check(ErrorBars(), 3, false, style, alpha, reversedDiffers: true);
    }

    /// <summary>
    /// Two half-transparent elements of the same color are darker where they overlap than where one lies, and the same lines
    /// of a constant color, one shape, are not (design §4.1 "重なり").
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Two crossing rules of one color at alpha 128, width 3.
    ///
    /// Steps:
    /// - Draw them as element lines; then as one polyline broken by NaN of that color.
    ///
    /// Expected:
    /// - The element lines' crossing pixel is darker than a pixel of one rule; the polyline's crossing pixel equals it.
    /// </remarks>
    [Fact]
    public void SameColor_TranslucentOverlap_IsDarkerThanOne()
    {
        var color = new Color(20, 40, 160, 128);
        var style = new LineStyle(color, 3);
        var records = new[]
        {
            new ElementLineRecord(new Vector2(48.5f, 4), new Vector2(48.5f, 92), 0, RenderList.PackPremultiplied(color)),
            new ElementLineRecord(new Vector2(4, 48.5f), new Vector2(92, 48.5f), 0, RenderList.PackPremultiplied(color)),
        };
        var elements = Draw(list => Record(list, records, 1, false, style));
        var shape = Draw(list => list.DrawPolyline([new(48.5f, 4), new(48.5f, 92), new(float.NaN, float.NaN), new(4, 48.5f), new(92, 48.5f)], style));
        int At(int x, int y) => ((y * Size) + x) * 4;
        Assert.True(elements[At(48, 48)] < elements[At(48, 20)] - 20, "the crossing of two elements is darker than one element");
        Assert.Equal(shape[At(48, 20)], shape[At(48, 48)]);
    }

    /// <summary>A call of element lines is one draw call, whatever its number of elements (design §5.3 "重なる順").</summary>
    /// <remarks>
    /// Preconditions:
    /// - A list of 1 rule, and one of 1,000 rules, in one call each.
    ///
    /// Steps:
    /// - Record each and count its calls and commands.
    ///
    /// Expected:
    /// - One call of element lines each, holding every element, and one command; the backend draws a call with one
    ///   DrawInstanced.
    /// </remarks>
    [Fact]
    public void Calls_AreOneDrawWhateverTheElements()
    {
        foreach (var count in new[] { 1, 1000 })
        {
            var records = Enumerable
                .Range(0, count)
                .Select(i => new ElementLineRecord(new Vector2(i % 90, 2), new Vector2(i % 90, 90), 0, RenderList.PackPremultiplied(Palette[i % 4])))
                .ToArray();
            var list = new RenderList();
            Record(list, records, 1, false, new LineStyle(default, 1));
            Assert.Equal(1, list.ElementLineCalls.Length);
            Assert.Equal(count, list.ElementLineCalls[0].Count);
            Assert.Equal(1, list.Commands.ToArray().Count(command => command.Kind == RenderCommandKind.ElementLines));
        }
    }

    /// <summary>
    /// The styles that are not round and solid: one dash and gap (its owner by the dashed distance, Issue #810 Decision 2),
    /// the error bar's seam where its line's dash covers a gap of its cap, butt and square caps, and three intervals or more,
    /// on rules, segments, and error bars.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Style 0: round caps, dash (4, 2); 1: the same, width 3, caps of half length 2 (the seam of decision 2); 2: butt caps;
    ///   3: square caps; 4: dash (5, 2, 1, 2); 5: butt caps and dash (3, 2, 1, 2).
    ///
    /// Steps:
    /// - Draw the three calls in each style, half-transparent.
    ///
    /// Expected:
    /// - Within the reference's tolerance of the record order's reference.
    /// </remarks>
    [Theory]
    [MemberData(nameof(Styles))]
    public void Styles_MatchTheReference(int kind)
    {
        var style = StyleOf(kind);
        Check(Rules(), 1, false, style, 160, reversedDiffers: false);
        Check(Segments(), 1, false, style, 160, reversedDiffers: false);
        Check(ErrorBars(), 3, false, style, 160, reversedDiffers: false);
        if (kind == 1)
        {
            // The seam of decision 2: a bar whose YMax 33.7 puts its line's dash over a gap of its cap.
            var seam = new[] { new ElementLineRecord(new Vector2(20.5f, 70), new Vector2(20.5f, 33.7f), 2, 0) };
            Check(seam, 3, false, style, 255, reversedDiffers: false);
        }
    }

    /// <summary>
    /// A flipped error bar takes its caps along y, and a bar of length 0 (YMin = YMax) draws its caps either way (Issue #799
    /// Decision 6).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Horizontal error bars with caps along y; bars of length 0 with caps along x and along y; width 3, round and butt.
    ///
    /// Steps:
    /// - Draw them.
    ///
    /// Expected:
    /// - Within the reference's tolerance.
    /// </remarks>
    [Theory]
    [InlineData(LineCap.Round)]
    [InlineData(LineCap.Butt)]
    public void Flipped_AndOfLengthZero_MatchTheReference(LineCap cap)
    {
        var style = new LineStyle(default, 3) { Cap = cap };
        ElementLineRecord[] flipped =
        [
            new(new Vector2(10, 30.3f), new Vector2(80, 30.3f), 5, 0),
            new(new Vector2(30, 40.6f), new Vector2(60.2f, 40.6f), 4, 1),
        ];
        Check(flipped, 3, true, style, 200, reversedDiffers: false);
        ElementLineRecord[] zero = [new(new Vector2(30.4f, 50.5f), new Vector2(30.4f, 50.5f), 6, 2)];
        Check(zero, 3, false, style, 200, reversedDiffers: false);
        Check(zero, 3, true, style, 200, reversedDiffers: false);
    }

    /// <summary>
    /// A polar panel's rules and error bars, radial lines and arcs, match the reference that measures the distance to the arc
    /// and the dashes along the arc's length, in each style, theta = x and theta = y (design §5.3 "polar", Issue #810 Decision
    /// 8): the pixels at the sectors' borders and at the seams of an error bar's arc and radial lines are composited once.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A center at (48, 48) and radii [6, 44.25]; full circles, radial lines, error bars with arc caps (theta = x) and with
    ///   radial caps on an arc (theta = y), crossing; a radial line that runs past the outer radius and one into the hole, cut
    ///   there; an arc cap outside the radii, left out; the six styles, half-transparent.
    /// - No part's length a whole period of (4, 2) or (5, 2, 1, 2): a dash would start exactly at its end, a point whose side
    ///   float rounding picks.
    ///
    /// Steps:
    /// - Draw each call; read back.
    ///
    /// Expected:
    /// - Within the reference's tolerance.
    /// </remarks>
    [Theory]
    [MemberData(nameof(Styles))]
    public void Polar_ArcsAndRadialLines_MatchTheReference(int kind)
    {
        var style = StyleOf(kind) with { Width = kind == 1 ? 3 : 2 };
        var center = new Vector2(48, 48);
        var polar = new ElementLinePolar(true, center, 6, 44.25f, 0, CapsArcs: true);
        static uint C(int i) => (uint)(i % 4);
        ElementLineRecord[] rules =
        [
            new(new Vector2(0.3f, 20.5f), new Vector2(0.3f + (2 * MathF.PI), 20.5f), 0, C(0)),
            new(new Vector2(1.1f, 6), new Vector2(1.1f, 44), 0, C(1)),
            new(new Vector2(2.9f, 30), new Vector2(2.9f, 60), 0, C(2)),
            new(new Vector2(-0.7f, 2), new Vector2(-0.7f, 36.2f), 0, C(3)),
            new(new Vector2(0, 33.3f), new Vector2(-2 * MathF.PI, 33.3f), 0, C(1)),
        ];
        Check(rules, 1, false, style, 160, reversedDiffers: false, polar);
        ElementLineRecord[] bars =
        [
            new(new Vector2(0.8f, 12), new Vector2(0.8f, 38.4f), 0.12f, C(0)),
            new(new Vector2(0.95f, 20), new Vector2(0.95f, 30.3f), 0.2f, C(1)),
            new(new Vector2(4, 30), new Vector2(4, 50), 0.1f, C(2)),
        ];
        Check(bars, 3, false, style, 160, reversedDiffers: false, polar);
        ElementLineRecord[] arcs =
        [
            new(new Vector2(0.4f, 25.5f), new Vector2(2.2f, 25.5f), 4, C(3)),
            new(new Vector2(-1, 34.2f), new Vector2(1.5f, 34.2f), 2.75f, C(0)),
        ];
        Check(arcs, 3, false, style, 160, reversedDiffers: false, polar with { CapsArcs = false });
    }

    /// <summary>
    /// A polar panel's segments of their own colors, sent as their ends, match the reference that draws each segment as its
    /// chain of chords, joined round, the cap at its two ends only, the dashes along the whole chain, each segment over the
    /// last (design §5.3 "らせんの segment", Issue #810 Decisions 3, 10, and 15).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Three spirals of 20 to 40 chords each, crossing, on a center at (48, 48); the six styles, half-transparent.
    ///
    /// Steps:
    /// - Write each as an element of its (θ, ρ) ends and its first chord's number; draw the call; read back.
    ///
    /// Expected:
    /// - Within the reference's tolerance, of the chains of the points k / n of the linear map from end to end, in double.
    /// </remarks>
    [Theory]
    [MemberData(nameof(Styles))]
    public void Polar_SpiralSegments_MatchTheReference(int kind)
    {
        var style = StyleOf(kind) with { Width = kind == 1 ? 3 : 2 };
        var list = new RenderList();
        var space = list.ElementLineSpace(Spirals.Length);
        var chords = 0;
        for (var i = 0; i < Spirals.Length; i++)
        {
            var (start, end, n) = Spirals[i];
            space[i] = new ElementLineRecord(start, end, RenderList.ChordBits(chords), RenderList.PackPremultiplied(Palette[i] with { A = 160 }));
            chords += n;
        }

        list.DrawPolarSegmentLines(Spirals.Length, style, new Vector2(48, 48), chords);
        var reference = Spirals.Select((spiral, i) => Element.Of(Palette[i] with { A = 160 }, ChainOf(spiral))).ToArray();
        AssertDrawn(list, reference, style, reversedDiffers: false);
    }

    /// <summary>
    /// A polar panel's segments of one color, sent as their ends, are one shape (design §5.5.3 "線のまとめ方", Issue #810
    /// Decision 15): they match the reference that draws the union of their chains of chords once, joined round, the cap at
    /// each segment's two ends only, the dashes along each chain from its start; a pixel two segments cover is not darker.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The three crossing spirals of the test above, in one color, half-transparent; the six styles, and solid round.
    ///
    /// Steps:
    /// - Record them as one call of polar segments; draw; read back.
    ///
    /// Expected:
    /// - Within the reference's tolerance of one element of the three chains, its unsampled coverage kept as 8 bits as the
    ///   polylines' R8 texture keeps it.
    /// </remarks>
    [Theory]
    [MemberData(nameof(Styles))]
    [InlineData(6)]
    public void Polar_OneColorSpiralSegments_AreOneShape(int kind)
    {
        var color = Palette[1] with { A = 160 };
        var style = (kind == 6 ? new LineStyle(default, 2) : StyleOf(kind) with { Width = kind == 1 ? 3 : 2 }) with { Color = color };
        var list = new RenderList();
        list.DrawPolarSegments([.. Spirals.Select(s => new PolarSegment(s.Start, s.End, s.Chords))], new Vector2(48, 48), style);
        var reference = new[] { Element.Of(color, [.. Spirals.Select(ChainOf)]) };
        AssertDrawn(list, reference, style, reversedDiffers: false, eightBits: true);
    }

    /// <summary>
    /// A corner of a polar segment's chords adds only its round join's sector, in both forms of a polar segment (design §5.3
    /// "らせんの segment"): a dash that ends on a corner or just past it ends there, not a half width further; and a few coarse
    /// chords' dashes lie at the sum of their lengths.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - One of the two corner shapes, half-transparent, on a center at (48, 48); round dashes (4, 2) (R2's distance) and
    ///   dashes (3, 2, 1, 2) with butt caps (R4's samples); of its own color, or a layer of one color.
    ///
    /// Steps:
    /// - Draw it; read back.
    ///
    /// Expected:
    /// - Within the reference's tolerance of its chain of chords; for one color, its unsampled coverage kept as 8 bits.
    /// </remarks>
    [Theory]
    [MemberData(nameof(CornerCases))]
    public void Polar_SegmentCorners_AddOnlyTheirSector(int shape, int kind, bool colored)
    {
        var color = Palette[3] with { A = 160 };
        var style = StyleOf(kind) with { Width = 2, Color = color };
        var spiral = CornerShapes[shape];
        var list = new RenderList();
        if (colored)
        {
            list.ElementLineSpace(1)[0] = new ElementLineRecord(
                spiral.Start,
                spiral.End,
                RenderList.ChordBits(0),
                RenderList.PackPremultiplied(color)
            );
            list.DrawPolarSegmentLines(1, style, new Vector2(48, 48), spiral.Chords);
        }
        else
        {
            list.DrawPolarSegments([new PolarSegment(spiral.Start, spiral.End, spiral.Chords)], new Vector2(48, 48), style);
        }

        AssertDrawn(list, [Element.Of(color, ChainOf(spiral))], style, reversedDiffers: false, eightBits: !colored);
    }

    public static TheoryData<int, int, bool> CornerCases()
    {
        var data = new TheoryData<int, int, bool>();
        for (var shape = 0; shape < CornerShapes.Length; shape++)
        {
            foreach (var kind in new[] { 0, 5 })
            {
                data.Add(shape, kind, true);
                data.Add(shape, kind, false);
            }
        }

        return data;
    }

    /// <summary>
    /// The dashes of a long spiral of many chords lie at their length along the whole chain, in both forms of a polar
    /// segment (design §5.3 "らせんの segment": the start of chord k along its segment in closed form, Issue #810 Decision
    /// 15): a start that drifts from the chain's length moves the dashes of the outer turns off the reference's.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - One spiral of three turns, ρ from 6 to 44 pixels (about 470 pixels long), of 400 chords; the dashed styles,
    ///   half-transparent; of its own color, or a layer of one color.
    ///
    /// Steps:
    /// - Draw it; read back.
    ///
    /// Expected:
    /// - Within the reference's tolerance of its chain of chords dashed from its start; for one color, its unsampled
    ///   coverage kept as 8 bits as the polylines' R8 texture keeps it.
    /// </remarks>
    [Theory]
    [InlineData(0, true)]
    [InlineData(4, true)]
    [InlineData(5, true)]
    [InlineData(0, false)]
    [InlineData(4, false)]
    [InlineData(5, false)]
    public void Polar_LongSpiral_DashesAlongItsLength(int kind, bool colored)
    {
        var color = Palette[2] with { A = 160 };
        var style = StyleOf(kind) with { Width = 2, Color = color };
        var spiral = (Start: new Vector2(0, 6), End: new Vector2(6 * MathF.PI, 44), Chords: 400);
        var list = new RenderList();
        if (colored)
        {
            list.ElementLineSpace(1)[0] = new ElementLineRecord(
                spiral.Start,
                spiral.End,
                RenderList.ChordBits(0),
                RenderList.PackPremultiplied(color)
            );
            list.DrawPolarSegmentLines(1, style, new Vector2(48, 48), spiral.Chords);
        }
        else
        {
            list.DrawPolarSegments([new PolarSegment(spiral.Start, spiral.End, spiral.Chords)], new Vector2(48, 48), style);
        }

        AssertDrawn(list, [Element.Of(color, ChainOf(spiral))], style, reversedDiffers: false, eightBits: !colored);
    }

    /// <summary>
    /// A pixel of a polar segment of its own color looks only at the chords near it, and draws what all of its chords would
    /// (design §5.3 "らせんの segment", Issue #810 Decision 20): the chords' ranges in angle and radius hold every chord within
    /// the reach, for a radial segment (one angle), turns closer than the line's reach, an angle step past a turn (wrapped),
    /// angles that fall, chords of nearly half a turn that pass near the center, and a step of nearly a turn whose chords
    /// fall; a segment of a few chords, looked at whole.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - One segment of its own color, half-transparent, on a center at (48, 48), of one of those seven shapes; round dashes
    ///   (4, 2) (R2's distance), square caps (R4's samples), and dashes (3, 2, 1, 2) with butt caps.
    ///
    /// Steps:
    /// - Write it as an element of its (θ, ρ) ends and its chords; draw; read back.
    ///
    /// Expected:
    /// - Within the reference's tolerance of its chain of chords, built in double from the same points.
    /// </remarks>
    [Theory]
    [MemberData(nameof(NearbyCases))]
    public void Polar_SpiralOwner_LooksOnlyAtNearbyChords(int shape, int kind)
    {
        var color = Palette[3] with { A = 160 };
        var style = StyleOf(kind) with { Width = 2 };
        var spiral = NearbyShapes[shape];
        var list = new RenderList();
        list.ElementLineSpace(1)[0] = new ElementLineRecord(spiral.Start, spiral.End, RenderList.ChordBits(0), RenderList.PackPremultiplied(color));
        list.DrawPolarSegmentLines(1, style, new Vector2(48, 48), spiral.Chords);
        AssertDrawn(list, [Element.Of(color, ChainOf(spiral))], style, reversedDiffers: false);
    }

    public static TheoryData<int, int> NearbyCases()
    {
        var data = new TheoryData<int, int>();
        for (var shape = 0; shape < NearbyShapes.Length; shape++)
        {
            foreach (var kind in new[] { 0, 3, 5 })
            {
                data.Add(shape, kind);
            }
        }

        return data;
    }

    /// <summary>
    /// A radial segment of 10 chords; 6 turns from ρ 20 to 26 (a pixel apart, inside a width of 2); a step of a turn and 0.05
    /// radians (the chords of a 2-radian arc); falling angles; chords of π − 0.2 radians, near the center; a step of a turn
    /// less 0.3 radians (chords that fall 0.3 radians each, though the step rises); 6 chords, looked at whole. All but the
    /// last pass the 8 chords that the shader looks at whole.
    /// </summary>
    private static readonly (Vector2 Start, Vector2 End, int Chords)[] NearbyShapes =
    [
        (new Vector2(0.7f, 8), new Vector2(0.7f, 44), 10),
        (new Vector2(0, 20), new Vector2(12 * MathF.PI, 26), 600),
        (new Vector2(0.3f, 30), new Vector2(0.3f + (40 * 2 * MathF.PI) + 2, 30), 40),
        (new Vector2(4, 40), new Vector2(0.5f, 15), 40),
        (new Vector2(0.4f, 30), new Vector2(0.4f + (12 * (MathF.PI - 0.2f)), 36), 12),
        (new Vector2(0.3f, 30), new Vector2(0.3f + (40 * ((2 * MathF.PI) - 0.3f)), 36), 40),
        (new Vector2(1, 10), new Vector2(4, 40), 6),
    ];

    /// <summary>
    /// A radial segment of 17 chords of 2.25 pixels, where a dash of (3, 2, 1, 2) ends on a corner (at 27) and 0.5 and 0.75
    /// pixels past corners (at 14 and 30), its end (38.25) inside a dash of (4, 2), not on one's start (where R2's distance
    /// draws a dash that only touches the end, Decision 17); 3 chords of 1 radian, coarser than PolarMap makes, their length
    /// along summed.
    /// </summary>
    private static readonly (Vector2 Start, Vector2 End, int Chords)[] CornerShapes =
    [
        (new Vector2(0.7f, 8), new Vector2(0.7f, 46.25f), 17),
        (new Vector2(1, 10), new Vector2(4, 40), 3),
    ];

    /// <summary>Three spirals that cross: the (θ, ρ) of their ends from a center at (48, 48), and their chords.</summary>
    private static readonly (Vector2 Start, Vector2 End, int Chords)[] Spirals =
    [
        (new Vector2(0.2f, 10), new Vector2(3.5f, 40), 30),
        (new Vector2(2.5f, 40), new Vector2(4.5f, 12), 20),
        (new Vector2(-1, 20), new Vector2(1.5f, 42), 35),
    ];

    /// <summary>Returns a spiral's chain: the points k / n of the linear map of θ and ρ from end to end, in double.</summary>
    private static Chain ChainOf((Vector2 Start, Vector2 End, int Chords) spiral)
    {
        var (start, end, n) = spiral;
        return new Chain([
            .. Enumerable
                .Range(0, n + 1)
                .Select(k =>
                {
                    var t = (double)k / n;
                    var (theta, rho) = (start.X + ((end.X - start.X) * t), start.Y + ((end.Y - start.Y) * t));
                    return new Vector2d(48 + (rho * Math.Sin(theta)), 48 - (rho * Math.Cos(theta)));
                }),
        ]);
    }

    private static LineStyle StyleOf(int kind) =>
        kind switch
        {
            0 => new LineStyle(default, 2, new LineDash(4, 2)),
            1 => new LineStyle(default, 3, new LineDash(4, 2)),
            2 => new LineStyle(default, 2) { Cap = LineCap.Butt },
            3 => new LineStyle(default, 2) { Cap = LineCap.Square },
            4 => new LineStyle(default, 2, LineDash.Of(5, 2, 1, 2)),
            _ => new LineStyle(default, 2, LineDash.Of(3, 2, 1, 2)) { Cap = LineCap.Butt },
        };

    private static ElementLineRecord[] Rules() =>
        [
            new(new Vector2(30.5f, 4), new Vector2(30.5f, 92), 0, 0),
            new(new Vector2(4, 40.3f), new Vector2(92, 40.3f), 0, 1),
            new(new Vector2(33.6f, 4), new Vector2(33.6f, 92), 0, 2),
            new(new Vector2(4, 43.2f), new Vector2(92, 43.2f), 0, 3),
        ];

    private static ElementLineRecord[] Segments() =>
        [
            new(new Vector2(5.2f, 80.1f), new Vector2(88.9f, 10.6f), 0, 0),
            new(new Vector2(8.7f, 12.4f), new Vector2(85.3f, 78.2f), 0, 1),
            new(new Vector2(40.1f, 3.3f), new Vector2(47.9f, 90.6f), 0, 2),
            new(new Vector2(47.9f, 90.6f), new Vector2(90.2f, 60.1f), 0, 3),
        ];

    private static ElementLineRecord[] ErrorBars() =>
        [
            new(new Vector2(30.5f, 70.2f), new Vector2(30.5f, 20.6f), 6, 0),
            new(new Vector2(34.3f, 60.4f), new Vector2(34.3f, 30.1f), 5, 1),
            new(new Vector2(60.5f, 50.5f), new Vector2(60.5f, 50.5f), 4, 2),
            new(new Vector2(62.2f, 80.3f), new Vector2(62.2f, 47.9f), 7, 3),
        ];

    /// <summary>Draws a call of records whose colors are palette indices, and compares it with the reference.</summary>
    private static void Check(
        ElementLineRecord[] records,
        int parts,
        bool capsAlongY,
        LineStyle style,
        byte alpha,
        bool reversedDiffers,
        ElementLinePolar polar = default
    )
    {
        var colored = records.Select(r => r with { Color = RenderList.PackPremultiplied(Palette[r.Color] with { A = alpha }) }).ToArray();
        var list = new RenderList();
        Record(list, colored, parts, capsAlongY, style, polar);
        var reference = colored.Select(r => Element.Of(Unpack(r.Color), PartsOf(r, parts, capsAlongY, polar, list))).ToArray();
        AssertDrawn(list, reference, style, reversedDiffers);
    }

    private static void Record(
        RenderList list,
        ElementLineRecord[] records,
        int parts,
        bool capsAlongY,
        LineStyle style,
        ElementLinePolar polar = default
    )
    {
        records.CopyTo(list.ElementLineSpace(records.Length));
        if (polar.Enabled)
        {
            var sectors = 1;
            foreach (var r in records)
            {
                if (r.A.X != r.B.X)
                {
                    sectors = Math.Max(sectors, ElementLinePolar.SectorsOf(r.A.Y, r.B.X - r.A.X));
                }

                if (parts == 3 && polar.CapsArcs)
                {
                    sectors = Math.Max(sectors, Math.Max(ElementLinePolar.SectorsOf(r.A.Y, 2 * r.Cap), ElementLinePolar.SectorsOf(r.B.Y, 2 * r.Cap)));
                }
            }

            list.DrawPolarElementLines(records.Length, parts, style, polar with { Sectors = sectors });
            return;
        }

        list.DrawElementLines(records.Length, parts, style, capsAlongY);
    }

    /// <summary>The parts of an element as the design states them (§5.3 "部品と四角" and "polar").</summary>
    private static Part[] PartsOf(ElementLineRecord r, int parts, bool capsAlongY, ElementLinePolar polar, RenderList list)
    {
        if (!polar.Enabled)
        {
            var axis = capsAlongY ? new Vector2(0, r.Cap) : new Vector2(r.Cap, 0);
            Part line = new Line(r.A, r.B);
            return parts == 1 ? [line] : [line, new Line(r.A - axis, r.A + axis), new Line(r.B - axis, r.B + axis)];
        }

        Vector2d center = polar.Center;
        var result = new List<Part>();
        Add(r.A.X == r.B.X ? Radial(r.A.X, r.A.Y, r.B.Y) : ArcOf(r.A.Y, r.A.X, r.B.X));
        if (parts == 3)
        {
            foreach (var end in new[] { r.A, r.B })
            {
                Add(polar.CapsArcs ? ArcOf(end.Y, end.X - r.Cap, end.X + r.Cap) : Radial(end.X, end.Y - r.Cap, end.Y + r.Cap));
            }
        }

        return [.. result];

        void Add(Part? part)
        {
            if (part is not null)
            {
                result.Add(part);
            }
        }

        // A radial line cut to the radii, from A's side; an arc outside them is left out.
        Part? Radial(double theta, double r0, double r1)
        {
            var (low, high) = (Math.Max(Math.Min(r0, r1), polar.Inner), Math.Min(Math.Max(r0, r1), polar.Outer));
            if (low > high)
            {
                return null;
            }

            var (s, t) = r0 <= r1 ? (low, high) : (high, low);
            return new Line(PointOf(theta, s), PointOf(theta, t));
        }

        Part? ArcOf(double rho, double t0, double t1) =>
            rho < polar.Inner || rho > polar.Outer ? null : new Arc(center, rho, t0, t1 < t0 ? -1 : 1, Math.Min(Math.Abs(t1 - t0), 2 * Math.PI));

        Vector2d PointOf(double theta, double rho) => center + (new Vector2d(Math.Sin(theta), -Math.Cos(theta)) * rho);
    }

    private static Color Unpack(uint packed)
    {
        // The palette's color whose premultiplied pack this is.
        foreach (var color in Palette)
        {
            for (var a = 0; a <= 255; a++)
            {
                var c = color with { A = (byte)a };
                if (RenderList.PackPremultiplied(c) == packed)
                {
                    return c;
                }
            }
        }

        throw new ArgumentException("Not a palette color.");
    }

    private static void AssertDrawn(RenderList list, Element[] reference, LineStyle style, bool reversedDiffers, bool eightBits = false)
    {
        var actual = Draw(list);
        var expected = Blank();
        var edges = new int[Size * Size];
        var counts = ElementLineReference.Draw(expected, Size, Size, reference, style, edges, eightBits);
        var (worst, at) = Worst(expected, actual, counts, edges);
        Assert.True(
            worst <= 0,
            $"Channel {at % 4} of pixel ({(at / 4) % Size}, {at / 4 / Size}) is off the record order's reference by {-worst} past its tolerance (covered by {counts[at / 4]}): expected {expected[at]}, got {actual[at]}."
        );
        if (reversedDiffers)
        {
            var reversed = Blank();
            _ = ElementLineReference.Draw(reversed, Size, Size, [.. reference.Reverse()], style);
            Assert.True(Worst(reversed, actual, counts, edges).Worst > 0, "the image differs from the reverse order's reference past the tolerance");
        }
    }

    /// <summary>
    /// Returns how far the worst channel lies past its tolerance (positive) or inside it, and where: 1, 2, or 4 where 1, 2, or
    /// more elements cover the pixel, and a sample's share of a channel, 8, more for each sample within 1e-3 pixels of an
    /// edge (the GPU's float atan2 and distance may put it on the other side).
    /// </summary>
    private static (int Worst, int At) Worst(byte[] expected, byte[] actual, int[] counts, int[] edges)
    {
        var (worst, at) = (int.MinValue, 0);
        for (var i = 0; i < expected.Length; i++)
        {
            var count = counts[i / 4];
            var tolerance =
                count <= 1 ? 1
                : count == 2 ? 2
                : 4;
            tolerance += 8 * edges[i / 4];
            var past = Math.Abs(expected[i] - actual[i]) - tolerance;
            if (past > worst)
            {
                (worst, at) = (past, i);
            }
        }

        return (worst, at);
    }

    private static byte[] Blank()
    {
        var image = new byte[Size * Size * 4];
        for (var i = 0; i < image.Length; i += 4)
        {
            // Four statements, not one tuple assignment (LineTests.Reference has the same note; Issues #117 and #287).
            image[i] = Background.R;
            image[i + 1] = Background.G;
            image[i + 2] = Background.B;
            image[i + 3] = Background.A;
        }

        return image;
    }

    private static byte[] Draw(Action<RenderList> record)
    {
        var list = new RenderList();
        record(list);
        return Draw(list);
    }

    private static byte[] Draw(RenderList list)
    {
        using var backend = D3D11Backend.Create(useWarp: true);
        using var target = backend.CreateRenderTarget(new RenderTargetDescription(Size, Size));
        target.Clear(Background);
        backend.Draw(target, list);
        var pixels = new byte[Size * Size * 4];
        target.ReadPixels(pixels);
        return pixels;
    }
}
