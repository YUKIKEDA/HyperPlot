// Polylines with joins or caps that are not round, or with more than one dash and gap (design §5.1, §5.3, row R4). Three
// passes per polyline, as Line.hlsl's, with the coverage kept as 32 samples a pixel instead of a distance:
//   1. SegmentVS (Line.hlsl) + SegmentMaskPS, then PieceVS + PieceMaskPS: each segment's box (cut flat at its ends, with
//      the caps of the dashes that end inside it) and each join and cap piece set the bits of the samples they cover in an
//      R32_UINT texture with InterlockedOr, so that the polyline is the exact union of its pieces at the samples.
//   2. BoundsVS (Line.hlsl) + MaskColorPS: the color times the share of the bits set.
//   3. BoundsVS + MaskZeroPS: 0 back for the next polyline.
// The constant buffer begins as Line.hlsl's, so that its vertex shaders read the same fields.
// A polar panel's segments of one color (design §5.3 "らせんの segment", Issue #810's decision 15) take SpiralSegmentVS in
// place of SegmentVS, with CoveragePS (Line.hlsl) when round, SpiralMaskPS otherwise: each segment record holds the (θ, ρ)
// of its ends and, in Along, the bits of its first chord's number among the call's, and the vertex shader makes chord k of
// §4.4 from them. The chords join round; only a segment's ends take the layer's cap.

cbuffer Line : register(b0)
{
    float2 InverseSize;
    uint SegmentStart;
    float HalfWidth;       // r
    uint PieceStart;
    uint Cap;              // 0 round, 1 butt, 2 square
    float DashOffset;
    uint IntervalCount;    // 0: solid; else 2 to 8, dash and gap in turn
    float4 Color;          // premultiplied, 0..1
    float4 Bounds;         // left, top, right, bottom in pixels
    float4 Ends[2];        // the ends of the intervals 0 to 7, summed from the pattern's start; the last one used is the period
    float2 Center;         // a polar panel's segments: the panel's center
    uint SpiralSegments;   // the call's segments
    uint SpiralChords;     // and its chords in all
};

struct Piece
{
    float2 Point;
    float2 In;             // a join's incoming direction; a cap's direction away from the line
    float2 Out;            // a join's outgoing direction
    uint Kind;             // 0 bevel, 1 miter, 2 disk, 3 square cap, 4 square
    uint Unused;           // 32 bytes, as RenderList's PieceRecord
};

StructuredBuffer<Piece> Pieces : register(t1);
RWTexture2D<uint> Mask : register(u0);
Texture2D<uint> MaskView : register(t0);

struct SegmentVertex
{
    float4 Position : SV_Position;
    nointerpolation float2 Start : START;
    nointerpolation float2 End : END;
    nointerpolation float Along : ALONG;
};

struct PieceVertex
{
    float4 Position : SV_Position;
    nointerpolation float2 Point : POINT;
    nointerpolation float2 In : IN;
    nointerpolation float2 Out : OUT;
    nointerpolation uint Kind : KIND;
};

// Sample i of a pixel: an n-rooks pattern, one sample in each of the 32 rows and 32 columns (design §5.3).
float2 SampleAt(uint i)
{
    return float2((i + 0.5) / 32.0, (((13 * i) & 31) + 0.5) / 32.0);
}

float IntervalEnd(uint i)
{
    return Ends[(i >> 2) & 1][i & 3];
}

float4 ToClip(float2 pixel)
{
    return float4(pixel.x * InverseSize.x * 2 - 1, 1 - pixel.y * InverseSize.y * 2, 0, 1);
}

// Whether a point at a along the segment and c across it lies in the dash [from, to] (along the segment). An end inside the
// segment gets the cap; an end at 0 or at the segment's length, or past them, is cut flat, since the pieces of the CPU (the
// join, or the cap where a dash ends at a joint) cover it there.
bool InDash(float a, float c, float from, float to, float length)
{
    float low = max(from, 0);
    float high = min(to, length);
    bool zero = from == to && from > 0 && from < length;
    if (!(high > low) && !zero)
    {
        return false;
    }

    bool startCap = from > 0;
    bool endCap = to < length;
    if (Cap == 2)
    {
        low -= startCap ? HalfWidth : 0;
        high += endCap ? HalfWidth : 0;
    }

    if (abs(c) <= HalfWidth && a >= low && a <= high && (Cap != 1 || high > low))
    {
        return true;
    }

    if (Cap == 0)
    {
        float r2 = HalfWidth * HalfWidth;
        return (startCap && dot(float2(a - low, c), float2(a - low, c)) <= r2) || (endCap && dot(float2(a - high, c), float2(a - high, c)) <= r2);
    }

    return false;
}

void SegmentMaskPS(SegmentVertex input)
{
    int2 pixel = int2(input.Position.xy);
    float2 direction = input.End - input.Start;
    float length = sqrt(dot(direction, direction));
    float2 tangent = length > 1e-6 ? direction / length : float2(1, 0);
    float2 normal = float2(-tangent.y, tangent.x);

    // The pixel's samples lie within √2 / 2 of its center. A pixel farther than that past the reach of every shape of the
    // segment (half the width across; half the width past the ends, where a dash's cap can reach) is left at once.
    float2 center = float2(pixel) + 0.5 - input.Start;
    float ac = dot(center, tangent);
    float cc = dot(center, normal);
    float margin = HalfWidth + 0.7072;
    if (abs(cc) > margin || ac < -margin || ac > length + margin)
    {
        return;
    }

    uint bits = 0;
    if (IntervalCount == 0)
    {
        // Solid: a pixel wholly inside the box has every sample.
        if (abs(cc) <= HalfWidth - 0.7072 && ac >= 0.7072 && ac <= length - 0.7072)
        {
            InterlockedOr(Mask[pixel], 0xFFFFFFFFu);
            return;
        }

        [loop]
        for (uint i = 0; i < 32; i++)
        {
            float2 q = float2(pixel) + SampleAt(i) - input.Start;
            bits |= InDash(dot(q, tangent), dot(q, normal), 0, length, length) ? (1u << i) : 0u;
        }
    }
    else
    {
        // The dashes that can cover a sample of the pixel: those within the reach of the pixel's along range, gathered once
        // for the 32 samples. When more than 4 do (a pattern much shorter than the width), each sample looks at the dashes
        // of its own period and the two beside it: the dash nearest along the line covers whenever any does.
        float period = IntervalEnd(IntervalCount - 1);
        float shift = input.Along + DashOffset;
        // Kept in registers: every index of the array is a constant once the loops over it unroll.
        float2 spans[4];
        spans[0] = spans[1] = spans[2] = spans[3] = float2(1, 0);
        uint count = 0;
        bool many = false;
        float first = floor((ac - margin + shift) / period) - 1;
        float last = floor((ac + margin + shift) / period);
        [loop]
        for (float k = first; k <= last && !many; k++)
        {
            float base = k * period - shift;
            float start = 0;
            [loop]
            for (uint j = 0; j < IntervalCount; j += 2)
            {
                float2 span = float2(base + start, base + IntervalEnd(j));
                start = IntervalEnd(j + 1);
                if (span.y >= ac - margin && span.x <= ac + margin)
                {
                    many = count == 4 || many;
                    [unroll]
                    for (uint slot = 0; slot < 4; slot++)
                    {
                        spans[slot] = count == slot ? span : spans[slot];
                    }

                    count++;
                }
            }

            many = many || last - first > 8;
        }

        // The branch is taken once a pixel, outside the samples' loop: a loop that held both ways ran 3 times as long
        // (docs/benchmarks/r4-lines.md).
        if (!many && count == 1)
        {
            // One dash near the pixel, as for most pixels of a pattern longer than the width: the loop of a solid line.
            [loop]
            for (uint i = 0; i < 32; i++)
            {
                float2 q = float2(pixel) + SampleAt(i) - input.Start;
                bits |= InDash(dot(q, tangent), dot(q, normal), spans[0].x, spans[0].y, length) ? (1u << i) : 0u;
            }
        }
        else if (!many)
        {
            [loop]
            for (uint i = 0; i < 32; i++)
            {
                float2 q = float2(pixel) + SampleAt(i) - input.Start;
                float a = dot(q, tangent);
                float c = dot(q, normal);
                // HLSL's && and || evaluate both sides; [branch] skips the dashes a pixel does not have.
                bool inside = InDash(a, c, spans[0].x, spans[0].y, length);
                [branch]
                if (count > 1 && !inside)
                {
                    inside = InDash(a, c, spans[1].x, spans[1].y, length);
                    [branch]
                    if (count > 2 && !inside)
                    {
                        inside = InDash(a, c, spans[2].x, spans[2].y, length);
                        [branch]
                        if (count > 3 && !inside)
                        {
                            inside = InDash(a, c, spans[3].x, spans[3].y, length);
                        }
                    }
                }

                bits |= inside ? (1u << i) : 0u;
            }
        }
        else
        {
            [loop]
            for (uint i = 0; i < 32; i++)
            {
                float2 q = float2(pixel) + SampleAt(i) - input.Start;
                float a = dot(q, tangent);
                float c = dot(q, normal);
                bool inside = false;
                float k = floor((clamp(a, 0, length) + shift) / period);
                [loop]
                for (int dk = -1; dk <= 1 && !inside; dk++)
                {
                    float base = (k + dk) * period - shift;
                    float start = 0;
                    [loop]
                    for (uint j = 0; j < IntervalCount && !inside; j += 2)
                    {
                        inside = InDash(a, c, base + start, base + IntervalEnd(j), length);
                        start = IntervalEnd(j + 1);
                    }
                }

                bits |= inside ? (1u << i) : 0u;
            }
        }
    }

    if (bits != 0)
    {
        InterlockedOr(Mask[pixel], bits);
    }
}

// The outer normal of a join's direction: on the side away from the turn.
float2 Outer(float2 direction, float turn)
{
    return (turn > 0 ? -1 : 1) * float2(-direction.y, direction.x);
}

float Cross(float2 a, float2 b)
{
    return a.x * b.y - a.y * b.x;
}

// A square around the piece's point, as far as the piece reaches and 1 pixel more.
PieceVertex PieceVS(uint vertex : SV_VertexID, uint instance : SV_InstanceID)
{
    Piece piece = Pieces[PieceStart + instance];
    float reach = HalfWidth * 1.4143;
    if (piece.Kind == 1)
    {
        float2 sum = Outer(piece.In, Cross(piece.In, piece.Out)) + Outer(piece.Out, Cross(piece.In, piece.Out));
        reach = max(reach, 2 * HalfWidth / max(sqrt(dot(sum, sum)), 1e-6));
    }

    reach += 1;
    float2 corner = piece.Point + float2((vertex & 2) != 0 ? reach : -reach, (vertex & 1) != 0 ? reach : -reach);
    PieceVertex output;
    output.Position = ToClip(corner);
    output.Point = piece.Point;
    output.In = piece.In;
    output.Out = piece.Out;
    output.Kind = piece.Kind;
    return output;
}

// Whether q lies in the convex polygon of up to 4 corners, in either winding.
bool InPolygon(float2 q, float2 c0, float2 c1, float2 c2, float2 c3, uint count)
{
    float e0 = Cross(c1 - c0, q - c0);
    float e1 = Cross(c2 - c1, q - c1);
    float e2 = count == 3 ? Cross(c0 - c2, q - c2) : Cross(c3 - c2, q - c2);
    float e3 = count == 3 ? e2 : Cross(c0 - c3, q - c3);
    return (e0 >= 0 && e1 >= 0 && e2 >= 0 && e3 >= 0) || (e0 <= 0 && e1 <= 0 && e2 <= 0 && e3 <= 0);
}

bool InPiece(float2 q, PieceVertex piece)
{
    float r = HalfWidth;
    if (piece.Kind == 2)
    {
        return dot(q, q) <= r * r;
    }

    if (piece.Kind == 3 || piece.Kind == 4)
    {
        float a = dot(q, piece.In);
        float c = dot(q, float2(-piece.In.y, piece.In.x));
        return abs(c) <= r && a <= r && a >= (piece.Kind == 3 ? 0 : -r);
    }

    float turn = Cross(piece.In, piece.Out);
    if (turn == 0)
    {
        // A reversal: the bevel has no area.
        return false;
    }

    float2 a0 = Outer(piece.In, turn) * r;
    float2 b0 = Outer(piece.Out, turn) * r;
    if (piece.Kind == 0)
    {
        return InPolygon(q, float2(0, 0), a0, b0, b0, 3);
    }

    float2 sum = a0 + b0;
    float2 m = sum * (2 * r * r / dot(sum, sum));
    return InPolygon(q, float2(0, 0), a0, m, b0, 4);
}

void PieceMaskPS(PieceVertex input)
{
    int2 pixel = int2(input.Position.xy);
    uint bits = 0;
    float2 center = float2(pixel) + 0.5 - input.Point;

    // A disk or a square reaches at most √2 half widths; a pixel past that and its own reach is left at once.
    if (input.Kind >= 2 && dot(center, center) > pow(HalfWidth * 1.4143 + 0.7072, 2))
    {
        return;
    }

    [loop]
    for (uint i = 0; i < 32; i++)
    {
        float2 q = float2(pixel) + SampleAt(i) - input.Point;
        bits |= InPiece(q, input) ? (1u << i) : 0u;
    }

    if (bits != 0)
    {
        InterlockedOr(Mask[pixel], bits);
    }
}

float4 MaskColorPS(float4 position : SV_Position) : SV_Target
{
    return Color * (countbits(MaskView.Load(int3(position.xy, 0))) / 32.0);
}

void MaskZeroPS(float4 position : SV_Position)
{
    Mask[int2(position.xy)] = 0;
}


// ---- A polar panel's segments of one color: the shader's chords ------------------------------------------------------

struct Segment
{
    float2 Start;          // (θ, ρ) of the segment's first end
    float2 End;            // of its other end
    float Along;           // the bits of its first chord's number among the call's
};

StructuredBuffer<Segment> Segments : register(t0);

struct SpiralVertex
{
    float4 Position : SV_Position;
    nointerpolation float2 Start : START;
    nointerpolation float2 End : END;
    nointerpolation float Along : ALONG;
    nointerpolation uint Ends : ENDS;   // 1: the chord is its segment's first; 2: its last
    nointerpolation float2 Before : BEFORE; // the chord before's direction in this chord's frame (InChordDash)
};

// The number of segment j's first chord among the call's; the call's chords in all for j past its last segment.
uint ChordStart(uint j)
{
    return j < SpiralSegments ? asuint(Segments[SegmentStart + j].Along) : SpiralChords;
}

// (sin x, cos x) good to a few float steps: x less the nearest multiple of π/2 in three parts (Cody and Waite), then the
// series on [−π/4, π/4]. WARP's own sin and cos moved a spiral's dash end
// about 0.01 pixels at a radius of 34 pixels, past ElementLineTests' tolerance (design §5.3).
float2 SinCos(float x)
{
    float q = round(x * 0.63661977);
    float r = ((x - q * 1.5703125) - q * 4.8375129699707031e-4) - q * 7.5497899548918822e-8;
    float r2 = r * r;
    float s = r * (1 - r2 / 6 * (1 - r2 / 20 * (1 - r2 / 42 * (1 - r2 / 72))));
    float c = 1 - r2 / 2 * (1 - r2 / 12 * (1 - r2 / 30 * (1 - r2 / 56)));
    uint quadrant = (uint)((int)q & 3);
    float2 v = (quadrant & 1) != 0 ? float2(c, -s) : float2(s, c);
    return quadrant >= 2 ? -v : v;
}

float2 ChordPoint(Segment segment, uint k, uint n)
{
    float t = (float)k / n;
    float theta = lerp(segment.Start.x, segment.End.x, t);
    float rho = lerp(segment.Start.y, segment.End.y, t);
    float2 v = SinCos(theta);
    return Center + rho * float2(v.x, -v.y);
}

// asinh(z) / z, 1 at 0.
float Asinhc(float z)
{
    float a = abs(z);
    return a < 1e-3 ? 1 - z * z / 6 : log(a + sqrt(a * a + 1)) / a;
}

// The length along a segment's chords from its start to chord k's start, in closed form, so that it costs the same for
// every k. Chord i of n is sqrt(p² + (s m_i)²) long, m_i its middle radius, s = 2 sin(δ / 2) for the angle step δ, and
// p = d √(1 − s² / 4) for the radius step d: the sum is the integral over m with the Euler–Maclaurin term, written as
// differences that divide by neither d nor s, so that arcs (d = 0) and radial lines (s = 0) come out exact.
// A segment of at most this many chords has its length along summed, as ElementLines.hlsl's.
static const uint FewChords = 8;

float ChordAlong(Segment segment, uint n, uint k)
{
    float rho0 = segment.Start.y;
    float d = (segment.End.y - rho0) / n;
    float sv = 2 * SinCos(abs(segment.End.x - segment.Start.x) / (2 * n)).x;
    float p = abs(d) * sqrt(max(1 - sv * sv / 4, 0));
    // A few chords are summed: the closed form holds only as far as the chords are as fine as PolarMap's (see the design).
    float along = 0;
    [branch]
    if (n <= FewChords)
    {
        [loop]
        for (uint i = 0; i < k; i++)
        {
            float m = sv * (rho0 + (i + 0.5) * d);
            along += sqrt(p * p + m * m);
        }
    }
    else
    {
        float v0 = sv * rho0;
        float v1 = sv * (rho0 + k * d);
        float w0 = sqrt(v0 * v0 + p * p);
        float w1 = sqrt(v1 * v1 + p * p);
        float sum = w1 + w0;
        float first = sum > 0 ? 0.5 * k * (sum / 2 + (v1 + v0) * (v1 + v0) / (2 * sum)) : 0;
        float cross = v1 * w0 + v0 * w1;
        float ratio = v1 + v0 > 1e-12 && cross > 0 ? (v1 + v0) / cross : 1 / max(p, 1e-30);
        float z = cross > 0 ? (v1 - v0) * (v1 + v0) / cross : 0;
        float second = 0.5 * p * p * k * ratio * Asinhc(z);
        float slope0 = w0 > 0 ? v0 / w0 : 0;
        float slope1 = w1 > 0 ? v1 / w1 : 0;
        along = first + second - d * sv * (slope1 - slope0) / 24;
    }

    return along;
}

// Instance i is chord i of the call: of the last segment whose first chord is not past i. Its quad reaches past it by √2
// half widths and 1 pixel. The length along the chords is read only when the line is dashed: IntervalCount, or a round
// line's Dashed at the same place, is not 0.
SpiralVertex SpiralSegmentVS(uint vertex : SV_VertexID, uint instance : SV_InstanceID)
{
    uint low = 0;
    uint high = SpiralSegments - 1;
    [loop]
    while (low < high)
    {
        uint middle = (low + high + 1) / 2;
        [flatten]
        if (ChordStart(middle) <= instance)
        {
            low = middle;
        }
        else
        {
            high = middle - 1;
        }
    }

    uint first = ChordStart(low);
    uint n = ChordStart(low + 1) - first;
    uint k = instance - first;
    Segment segment = Segments[SegmentStart + low];
    float2 s = ChordPoint(segment, k, n);
    float2 t = ChordPoint(segment, k + 1, n);
    float2 direction = t - s;
    float length = sqrt(dot(direction, direction));
    float2 tangent = length > 1e-6 ? direction / length : float2(1, 0);
    float2 normal = float2(-tangent.y, tangent.x);
    // √2 half widths whatever the cap: a round line's constants hold a dash where a masked one's hold the cap.
    float reach = HalfWidth * 1.4143 + 1;
    float side = (vertex & 1) != 0 ? 1 : -1;
    float2 corner = (vertex & 2) != 0 ? t + tangent * reach : s - tangent * reach;
    SpiralVertex output;
    output.Position = ToClip(corner + normal * side * reach);
    output.Start = s;
    output.End = t;
    output.Along = IntervalCount == 0 ? 0 : ChordAlong(segment, n, k);
    output.Ends = (k == 0 ? 1u : 0u) | (k == n - 1 ? 2u : 0u);
    float2 back = k > 0 ? s - ChordPoint(segment, k - 1, n) : tangent;
    float backLength = sqrt(dot(back, back));
    back = backLength > 1e-6 ? back / backLength : tangent;
    output.Before = float2(dot(back, tangent), dot(back, normal));
    return output;
}

// Whether a point at a along a chord and c across it lies in [from, to] with the given ends: the layer's cap where an end
// is the segment's end or a dash's own end (SVG 2 §13.5.7, as InDash), else a round join with the chord before or after.
// A join is its round sector alone, the points within the half width of the corner past the chord before's end and before
// this chord's start (before: the chord before's direction in this chord's frame), held by the chord after the corner: a
// whole disk would reach a half width past a dash's end that lies just past a corner.
bool InChordDash(float a, float c, float from, float to, bool capFrom, bool capTo, float2 before)
{
    bool squareFrom = capFrom && Cap == 2;
    bool squareTo = capTo && Cap == 2;
    float low = from - (squareFrom ? HalfWidth : 0);
    float high = to + (squareTo ? HalfWidth : 0);
    bool box = abs(c) <= HalfWidth && a >= low && a <= high && (!(capFrom && capTo && Cap == 1) || to > from);
    float r2 = HalfWidth * HalfWidth;
    float2 fromSide = float2(a - from, c);
    float2 toSide = float2(a - to, c);
    bool disks = Cap == 0 && ((capFrom && dot(fromSide, fromSide) <= r2) || (capTo && dot(toSide, toSide) <= r2));
    bool join = !capFrom && a <= from && dot(fromSide, fromSide) <= r2 && dot(fromSide, before) >= 0;
    return box || disks || join;
}

// Whether a point at a along a chord of a length, starting at along on its segment, lies in the segment's ink: solid, or
// the dashes of the point's period and of the two beside it, each cut to the chord; before as InChordDash's.
bool InChord(float a, float c, float length, float along, bool first, bool last, float2 before)
{
    if (IntervalCount == 0)
    {
        return InChordDash(a, c, 0, length, first, last, before);
    }

    float period = IntervalEnd(IntervalCount - 1);
    float k = floor((clamp(a, 0, length) + along + DashOffset) / period);
    bool inside = false;
    [loop]
    for (int dk = -1; dk <= 1; dk++)
    {
        float base = (k + dk) * period - DashOffset - along;
        float start = 0;
        [loop]
        for (uint j = 0; j < IntervalCount; j += 2)
        {
            float from = base + start;
            float to = base + IntervalEnd(j);
            start = IntervalEnd(j + 1);

            // A dash that only touches the chord's start from before it, or its end from past it, is not the chord's.
            bool off = to < 0 || from > length || (to == 0 && from < 0) || (from == length && to > length);
            inside = inside || (!off && InChordDash(a, c, max(from, 0), min(to, length), from >= 0 || first, to <= length || last, before));
        }
    }

    return inside;
}

// The samples of the pixel that the chord covers, ORed into the mask: the chords of a segment and the segments of the call
// set their union.
void SpiralMaskPS(SpiralVertex input)
{
    int2 pixel = int2(input.Position.xy);
    float2 direction = input.End - input.Start;
    float length = sqrt(dot(direction, direction));
    float2 tangent = length > 1e-6 ? direction / length : float2(1, 0);
    float2 normal = float2(-tangent.y, tangent.x);
    float2 center = float2(pixel) + 0.5 - input.Start;
    float margin = HalfWidth * (Cap == 2 ? 1.4143 : 1) + 0.7072;
    float ac = dot(center, tangent);
    float cc = dot(center, normal);
    if (abs(cc) > margin || ac < -margin || ac > length + margin)
    {
        return;
    }

    bool first = (input.Ends & 1u) != 0;
    bool last = (input.Ends & 2u) != 0;
    uint bits = 0;
    [loop]
    for (uint i = 0; i < 32; i++)
    {
        float2 q = float2(pixel) + SampleAt(i) - input.Start;
        bits |= InChord(dot(q, tangent), dot(q, normal), length, input.Along, first, last, input.Before) ? (1u << i) : 0u;
    }

    if (bits != 0)
    {
        InterlockedOr(Mask[pixel], bits);
    }
}
