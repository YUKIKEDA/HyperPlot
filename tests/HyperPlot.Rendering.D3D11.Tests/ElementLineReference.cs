using System.Numerics;

namespace HyperPlot.Rendering.D3D11.Tests;

/// <summary>
/// The CPU reference of the lines of their own colors (design §5.3 "線分ごとの色", §10 row R3e4), written from the design's
/// statements apart from the shaders: each element is drawn alone over the image, in the order given, its color times the
/// coverage of the union of its parts. With round caps and no dash or one dash and gap, the coverage is the length of
/// [−r, r] inside the pixel's box around the least distance from the pixel center to the ink: every dash of every part,
/// laid along the part from 0 (a chain of pieces along the whole chain). Otherwise it is the share of R4's 32 samples that
/// lie in any part's ink with its caps. An arc's ink in the samples is judged in (ρ (θq − θ0), ρq − ρ), as the design
/// states; its distance is the distance to the arc.
/// </summary>
internal static class ElementLineReference
{
    /// <summary>The four steps of 1e-3 pixels by which a sample near an edge is told.</summary>
    private static readonly Vector2d[] Around = [new(1e-3, 0), new(-1e-3, 0), new(0, 1e-3), new(0, -1e-3)];

    /// <summary>
    /// Draws the elements in order over an image of RGBA bytes, and returns how many elements cover each pixel. With
    /// <paramref name="edges"/>, also counts each pixel's samples that lie within 1e-3 pixels of a shape's edge, whose side a
    /// float implementation of the same shape may take the other way.
    /// With <paramref name="eightBits"/>, an unsampled coverage is kept as 8 bits before it is used, as the polylines' R8
    /// texture keeps it (LineReference); the sampled share of 32 needs no rounding.
    /// </summary>
    internal static int[] Draw(
        byte[] image,
        int width,
        int height,
        IReadOnlyList<Element> elements,
        LineStyle style,
        int[]? edges = null,
        bool eightBits = false
    )
    {
        var counts = new int[width * height];
        var r = style.Width / 2.0;
        var sampled = style.Cap != LineCap.Round || style.Dash is { Count: > 2 };
        var intervals = Intervals(style.Dash);
        foreach (var element in elements)
        {
            var all = element.Parts.SelectMany(part => InkOf(part, intervals, style.Dash?.Offset ?? 0, sampled).Pieces).ToArray();

            // Only the pieces near the pixel: its ink lies within r √2 of its stretch (a square cap's corner), the samples
            // and the points that tell an edge within √2 / 2 + 1e-3 of the pixel's center. A piece farther from the center
            // covers none of its samples and lies past r + 0.5, so it changes neither form of the coverage. The box is a
            // quick first test with more room.
            var reach = (r * Math.Sqrt(2)) + 0.72;
            var boxes = all.Select(cut => BoxOf(cut.Piece, reach + 1)).ToArray();
            var ink = new Ink([]);
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    ink.Pieces.Clear();
                    for (var i = 0; i < all.Length; i++)
                    {
                        if (
                            x + 1 >= boxes[i].Left
                            && x <= boxes[i].Right
                            && y + 1 >= boxes[i].Top
                            && y <= boxes[i].Bottom
                            && Distance(all[i].Piece, new Vector2d(x + 0.5, y + 0.5), all[i].From, all[i].To) <= reach
                        )
                        {
                            ink.Pieces.Add(all[i]);
                        }
                    }

                    if (ink.Pieces.Count == 0)
                    {
                        continue;
                    }

                    var coverage = sampled ? Sampled(ink, x, y, r, style.Cap, edges, (y * width) + x) : Solid(ink, new Vector2d(x + 0.5, y + 0.5), r);
                    if (eightBits && !sampled)
                    {
                        coverage = Math.Round(coverage * 255) / 255;
                    }

                    if (coverage <= 0)
                    {
                        continue;
                    }

                    counts[(y * width) + x]++;
                    var index = ((y * width) + x) * 4;
                    var alpha = element.A / 255.0 * coverage;

                    // Four statements, not one tuple assignment (LineTests.Reference has the same note; Issues #117 and #287).
                    image[index] = Blend(element.R, image[index], coverage, alpha);
                    image[index + 1] = Blend(element.G, image[index + 1], coverage, alpha);
                    image[index + 2] = Blend(element.B, image[index + 2], coverage, alpha);
                    image[index + 3] = Blend(element.A, image[index + 3], coverage, alpha);
                }
            }
        }

        return counts;
    }

    private static byte Blend(byte source, byte target, double coverage, double alpha) =>
        (byte)Math.Round((source * coverage) + (target * (1 - alpha)));

    /// <summary>Returns the dash intervals [from, to) of one pattern from 0, with its period; one solid interval when none.</summary>
    private static (List<(double From, double To)> Dashes, double Period) Intervals(LineDash? dash)
    {
        if (dash is not { } pattern)
        {
            return ([], 0);
        }

        var dashes = new List<(double, double)>();
        var at = 0.0;
        for (var i = 0; i < pattern.Count; i += 2)
        {
            dashes.Add((at, at + pattern[i]));
            at += pattern[i] + pattern[i + 1];
        }

        return (dashes, pattern.Period);
    }

    /// <summary>
    /// The ink of a part: the intervals along it, each with whether its ends take the cap (else a round join), clipped to the
    /// part, for a segment a list of pieces (a chain's pieces each), for an arc one; with the direction of the piece before
    /// in the piece's frame, for a join at its start.
    /// </summary>
    private static Ink InkOf(Part part, (List<(double From, double To)> Dashes, double Period) pattern, double offset, bool sampled)
    {
        var pieces = part switch
        {
            Chain chain => chain.Points.Zip(chain.Points.Skip(1)).Select(pair => (Part)new Line(pair.First, pair.Second)).ToArray(),
            _ => [part],
        };
        var lengths = pieces.Select(Length).ToArray();
        var starts = new double[pieces.Length];
        for (var i = 1; i < pieces.Length; i++)
        {
            starts[i] = starts[i - 1] + lengths[i - 1];
        }

        var total = starts[^1] + lengths[^1];
        var spans = new List<(double From, double To)>();
        if (pattern.Dashes.Count == 0)
        {
            spans.Add((0, total));
        }
        else
        {
            for (var k = (int)Math.Floor(offset / pattern.Period) - 1; (k * pattern.Period) - offset <= total; k++)
            {
                foreach (var (from, to) in pattern.Dashes)
                {
                    var (a, b) = ((k * pattern.Period) + from - offset, (k * pattern.Period) + to - offset);

                    // A dash wholly before the part or past it is not its. One that only touches an end is that point where the
                    // distance draws, as R2's dashed distance does (LineReference), and nothing where the samples do (R4's
                    // InDash cuts an end at the part's).
                    if (b < 0 || a > total || (sampled && ((b == 0 && a < 0) || (a == total && b > total))))
                    {
                        continue;
                    }

                    spans.Add((a, b));
                }
            }
        }

        // Each span cut to each piece: an end the cut makes inside the chain is a round join.
        var cuts = new List<(Part Piece, double From, double To, bool CapFrom, bool CapTo, Vector2d Before)>();
        foreach (var (a, b) in spans)
        {
            for (var i = 0; i < pieces.Length; i++)
            {
                var (from, to) = (Math.Max(a, starts[i]), Math.Min(b, starts[i] + lengths[i]));
                if (
                    to < from
                    || (
                        to == from
                        && b > a
                        && (to == starts[i] ? a < starts[i] && (sampled || i > 0) : b > starts[i] + lengths[i] && (sampled || i < pieces.Length - 1))
                    )
                )
                {
                    continue;
                }

                var capFrom = a >= starts[i] || i == 0;
                var capTo = b <= starts[i] + lengths[i] || i == pieces.Length - 1;
                cuts.Add((pieces[i], from - starts[i], to - starts[i], capFrom, capTo, i > 0 ? BeforeOf(pieces[i - 1], pieces[i]) : default));
            }
        }

        return new Ink(cuts);
    }

    /// <summary>Returns the direction of the line before in the frame of the line after: (along, across).</summary>
    private static Vector2d BeforeOf(Part before, Part after)
    {
        var (b, a) = ((Line)before, (Line)after);
        var back = (b.T - b.S) * (1 / (b.T - b.S).Length());
        var tangent = (a.T - a.S) * (1 / (a.T - a.S).Length());
        return new Vector2d(back.Dot(tangent), (back.X * -tangent.Y) + (back.Y * tangent.X));
    }

    /// <summary>Returns a box around a piece grown by a margin: a line's ends, or an arc's whole circle.</summary>
    private static (double Left, double Top, double Right, double Bottom) BoxOf(Part piece, double margin) =>
        piece switch
        {
            Line line => (
                Math.Min(line.S.X, line.T.X) - margin,
                Math.Min(line.S.Y, line.T.Y) - margin,
                Math.Max(line.S.X, line.T.X) + margin,
                Math.Max(line.S.Y, line.T.Y) + margin
            ),
            Arc arc => (
                arc.Center.X - arc.Rho - margin,
                arc.Center.Y - arc.Rho - margin,
                arc.Center.X + arc.Rho + margin,
                arc.Center.Y + arc.Rho + margin
            ),
            _ => throw new ArgumentException("A chain is cut into lines first."),
        };

    private static double Length(Part part) =>
        part switch
        {
            Line line => (line.T - line.S).Length(),
            Arc arc => arc.Rho * arc.Span,
            _ => throw new ArgumentException("A chain is cut into lines first."),
        };

    private static double Solid(Ink ink, Vector2d p, double r)
    {
        var d = double.PositiveInfinity;
        foreach (var cut in ink.Pieces)
        {
            d = Math.Min(d, Distance(cut.Piece, p, cut.From, cut.To));
        }

        return Math.Clamp(Math.Min(d + 0.5, r) - Math.Max(d - 0.5, -r), 0, 1);
    }

    /// <summary>Returns the distance from p to the stretch [from, to] along a line or an arc.</summary>
    private static double Distance(Part part, Vector2d p, double from, double to)
    {
        if (part is Line line)
        {
            var length = (line.T - line.S).Length();
            var tangent = length > 1e-9 ? (line.T - line.S) * (1 / length) : new Vector2d(1, 0);
            var along = Math.Clamp((p - line.S).Dot(tangent), from, to);
            return (p - (line.S + (tangent * along))).Length();
        }

        var arc = (Arc)part;
        var (a0, a1) = (from / Math.Max(arc.Rho, 1e-9), to / Math.Max(arc.Rho, 1e-9));
        var rel = arc.Relative(p);
        return rel >= a0 && rel <= a1
            ? Math.Abs((p - arc.Center).Length() - arc.Rho)
            : Math.Min((p - arc.PointAt(a0)).Length(), (p - arc.PointAt(a1)).Length());
    }

    private static double Sampled(Ink ink, int x, int y, double r, LineCap cap, int[]? edges, int pixel)
    {
        var count = 0;
        for (var i = 0; i < 32; i++)
        {
            // R4's n-rooks pattern (design §5.3): ((i + 0.5) / 32, ((13 i mod 32) + 0.5) / 32).
            var q = new Vector2d(x + ((i + 0.5) / 32), y + ((((13 * i) & 31) + 0.5) / 32));
            var inside = InInk(ink, q, r, cap);
            count += inside ? 1 : 0;
            if (edges is not null)
            {
                foreach (var step in Around)
                {
                    if (InInk(ink, q + step, r, cap) != inside)
                    {
                        edges[pixel]++;
                        break;
                    }
                }
            }
        }

        return count / 32.0;
    }

    private static bool InInk(Ink ink, Vector2d q, double r, LineCap cap)
    {
        foreach (var cut in ink.Pieces)
        {
            var (a, c) = Coordinates(cut.Piece, q);
            var (capFrom, capTo) = (cut.CapFrom ? cap : (LineCap?)null, cut.CapTo ? cap : (LineCap?)null);

            // An arc of more than half a turn comes near its start from past its end: its along a turn away too.
            var turn = cut.Piece is Arc { Span: > Math.PI } arc ? 2 * Math.PI * arc.Rho : 0;
            if (
                InShape(a, c, cut.From, cut.To, capFrom, capTo, r, cut.Before)
                || (
                    turn > 0
                    && (
                        InShape(a - turn, c, cut.From, cut.To, capFrom, capTo, r, cut.Before)
                        || InShape(a + turn, c, cut.From, cut.To, capFrom, capTo, r, cut.Before)
                    )
                )
            )
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>A point's place along a part and across it: on a line, its frame; on an arc, (ρ rel, ρq − ρ).</summary>
    private static (double Along, double Across) Coordinates(Part part, Vector2d q)
    {
        if (part is Line line)
        {
            var length = (line.T - line.S).Length();
            var tangent = length > 1e-9 ? (line.T - line.S) * (1 / length) : new Vector2d(1, 0);
            var v = q - line.S;
            return (v.Dot(tangent), (v.X * -tangent.Y) + (v.Y * tangent.X));
        }

        var arc = (Arc)part;
        return (arc.Rho * arc.Relative(q), (q - arc.Center).Length() - arc.Rho);
    }

    /// <summary>
    /// Whether (a, c) lies in [from, to] stroked half a width r with an end shape at each end (SVG 2 §13.5.7): butt cut flat,
    /// square half a width past, round a disk. A stretch of length 0 with butt ends is nothing. An end with no cap (null) is
    /// a round join with the piece beside it (SVG 2 §13.5.6): at the start, the join's round sector, the points within r of
    /// the corner past the end of the piece before (before: its direction in this frame) and before this start; at the end,
    /// nothing, the sector being the piece after's.
    /// </summary>
    private static bool InShape(double a, double c, double from, double to, LineCap? capFrom, LineCap? capTo, double r, Vector2d before)
    {
        if (to == from && capFrom == LineCap.Butt && capTo == LineCap.Butt)
        {
            return false;
        }

        var low = from - (capFrom == LineCap.Square ? r : 0);
        var high = to + (capTo == LineCap.Square ? r : 0);
        if (Math.Abs(c) <= r && a >= low && a <= high)
        {
            return true;
        }

        var (nearFrom, nearTo) = ((((a - from) * (a - from)) + (c * c)) <= r * r, (((a - to) * (a - to)) + (c * c)) <= r * r);
        return (capFrom == LineCap.Round && nearFrom)
            || (capTo == LineCap.Round && nearTo)
            || (capFrom is null && nearFrom && a <= from && (((a - from) * before.X) + (c * before.Y)) >= 0);
    }

    /// <summary>A part of an element: a line, an arc, or a chain of pieces that the dashes run along as one path.</summary>
    internal abstract record Part;

    /// <summary>A line on the target from S to T.</summary>
    internal sealed record Line(Vector2d S, Vector2d T) : Part;

    /// <summary>
    /// The arc of radius Rho about Center from the angle Start through Span radians in the direction Dir (θ from 12 o'clock
    /// clockwise on the target: the point is center + ρ (sin θ, −cos θ)).
    /// </summary>
    internal sealed record Arc(Vector2d Center, double Rho, double Start, double Dir, double Span) : Part
    {
        /// <summary>Returns a point's angle from the start along the arc, in the turn centered on the arc's middle.</summary>
        public double Relative(Vector2d q)
        {
            var v = q - Center;
            var rel = Dir * (Math.Atan2(v.X, -v.Y) - Start);
            var low = (Span / 2) - Math.PI;
            return rel - (2 * Math.PI * Math.Floor((rel - low) / (2 * Math.PI)));
        }

        public Vector2d PointAt(double rel)
        {
            var theta = Start + (Dir * rel);
            return Center + (new Vector2d(Math.Sin(theta), -Math.Cos(theta)) * Rho);
        }
    }

    /// <summary>A chain of pieces between points, joined round, the layer's cap at its two ends only.</summary>
    internal sealed record Chain(Vector2d[] Points) : Part;

    /// <summary>One element: its parts and its color premultiplied.</summary>
    internal sealed record Element(Part[] Parts, byte R, byte G, byte B, byte A)
    {
        public static Element Of(Color color, params Part[] parts) =>
            new(
                parts,
                Premultiplied.Multiply(color.R, color.A),
                Premultiplied.Multiply(color.G, color.A),
                Premultiplied.Multiply(color.B, color.A),
                color.A
            );
    }

    private sealed record Ink(List<(Part Piece, double From, double To, bool CapFrom, bool CapTo, Vector2d Before)> Pieces);

    internal readonly record struct Vector2d(double X, double Y)
    {
        public static Vector2d operator +(Vector2d a, Vector2d b) => new(a.X + b.X, a.Y + b.Y);

        public static Vector2d operator -(Vector2d a, Vector2d b) => new(a.X - b.X, a.Y - b.Y);

        public static Vector2d operator *(Vector2d a, double s) => new(a.X * s, a.Y * s);

        public static implicit operator Vector2d(Vector2 v) => new(v.X, v.Y);

        public double Dot(Vector2d b) => (X * b.X) + (Y * b.Y);

        public double Length() => Math.Sqrt(Dot(this));
    }
}
