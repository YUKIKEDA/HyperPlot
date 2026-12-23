// Polylines in three dimensions (design §5.3 "深度", §13.2 "行 K1", ADR 0004, row K1b). The CPU projects the points and cuts
// them at the near and the far face, so a segment is a straight line on the target whose depth runs evenly along it. The
// passes are those of Line.hlsl and LineMask.hlsl, whose constants, pieces, and samples these share, with depth added:
//   1. The coverage of each segment, tested (LESS_EQUAL, no write) at the depth of the segment's point nearest the
//      pixel's center: into R8 with MAX for a round line, into the 32-sample mask for the others.
//   2, 3. The color once over the target, and 0 back: BoundsVS with ColorPS and ZeroPS, or MaskColorPS and MaskZeroPS.
//   4. DepthMode.TestWrite: the same quads write that depth (LESS_EQUAL) where the segment or the piece alone covers half
//      of the pixel or more, for what is drawn later.
// The constants are always those of LineMask.hlsl: a round line's dash and gap are the first two of Ends.

#include "LineMask.hlsl"

struct Segment3D
{
    float3 Start;          // pixels, and the depth in [0, 1)
    float Along;           // the length along the drawn line from the start of its dash pattern to Start
    float3 End;
    float Unused;
};

StructuredBuffer<Segment3D> Segments3D : register(t0);
Texture2D<float> DepthView : register(t2);

struct Segment3DVertex
{
    // noperspective centroid: fxc asks for it of a pixel shader that writes SV_DepthGreaterEqual and does not run per sample
    // (X8000). The targets have one sample, so the centroid is the pixel's center.
    noperspective centroid float4 Position : SV_Position;
    nointerpolation float2 Start : START;
    nointerpolation float2 End : END;
    nointerpolation float2 Depths : DEPTHS;   // at Start and at End
    nointerpolation float Along : ALONG;
};

// As Line.hlsl's SegmentVS, at the depth of the nearer end: a pixel shader that promises a depth no nearer than the quad's
// (SV_DepthGreaterEqual) keeps the early depth test.
Segment3DVertex Segment3DVS(uint vertex : SV_VertexID, uint instance : SV_InstanceID)
{
    Segment3D segment = Segments3D[SegmentStart + instance];
    float2 direction = segment.End.xy - segment.Start.xy;
    float length = sqrt(dot(direction, direction));
    float2 tangent = length > 1e-6 ? direction / length : float2(1, 0);
    float2 normal = float2(-tangent.y, tangent.x);
    float reach = HalfWidth + 1;
    float side = (vertex & 1) != 0 ? 1 : -1;
    float2 corner = (vertex & 2) != 0 ? segment.End.xy + tangent * reach : segment.Start.xy - tangent * reach;
    Segment3DVertex output;
    output.Position = ToClip(corner + normal * side * reach);
    output.Position.z = min(segment.Start.z, segment.End.z);
    output.Start = segment.Start.xy;
    output.End = segment.End.xy;
    output.Depths = float2(segment.Start.z, segment.End.z);
    output.Along = segment.Along;
    return output;
}

// The depth of the segment's point nearest the pixel's center, never nearer than the quad's. A segment seen from its end,
// of no length on the target, shows its nearer end.
float NearestDepth(Segment3DVertex input)
{
    float2 direction = input.End - input.Start;
    float lengthSquared = dot(direction, direction);
    float nearer = min(input.Depths.x, input.Depths.y);
    float t = saturate(dot(input.Position.xy - input.Start, direction) / max(lengthSquared, 1e-12));
    return lengthSquared > 1e-12 ? max(input.Depths.x + (input.Depths.y - input.Depths.x) * t, nearer) : nearer;
}

// Distance from p to the part [from, to] of the segment, measured along it from its start; to < from means no part.
float PartDistance(float2 p, float2 start, float2 tangent, float from, float to)
{
    return to < from ? 1e9 : distance(p, start + tangent * clamp(dot(p - start, tangent), from, to));
}

// The share of the pixel a round line's segment covers: Line.hlsl's CoveragePS.
float RoundCoverage(Segment3DVertex input)
{
    float2 p = input.Position.xy;
    float2 direction = input.End - input.Start;
    float length = sqrt(dot(direction, direction));
    float2 tangent = length > 1e-6 ? direction / length : float2(1, 0);
    float d;
    if (IntervalCount == 0)
    {
        d = PartDistance(p, input.Start, tangent, 0, length);
    }
    else
    {
        // The dash at the point of the segment nearest p and the next one are the nearest.
        float on = Ends[0].x;
        float period = Ends[0].y;
        float shift = input.Along + DashOffset;
        float u = clamp(dot(p - input.Start, tangent), 0, length) + shift;
        float first = floor(u / period) * period - shift;
        float second = first + period;
        d = min(
            PartDistance(p, input.Start, tangent, max(first, 0), min(first + on, length)),
            PartDistance(p, input.Start, tangent, max(second, 0), min(second + on, length)));
    }

    return saturate(0.5 + HalfWidth - d) - saturate(0.5 - HalfWidth - d);
}

// Pass 1 of a round line that does not test depth.
float Coverage3DPS(Segment3DVertex input) : SV_Target
{
    return RoundCoverage(input);
}

// Pass 1 of a round line that tests.
float CoverageDepth3DPS(Segment3DVertex input, out float depth : SV_DepthGreaterEqual) : SV_Target
{
    depth = NearestDepth(input);
    return RoundCoverage(input);
}

// Pass 4 of a round line.
void RoundDepth3DPS(Segment3DVertex input, out float depth : SV_DepthGreaterEqual)
{
    depth = NearestDepth(input);
    if (RoundCoverage(input) < 0.5)
    {
        discard;
    }
}

// Whether the pixel already holds a nearer depth. The mask is an unordered view, whose writes a depth test after the shader
// does not take back, so the masked passes read the depth and test it here.
bool Hidden(float2 position, float depth)
{
    return depth > DepthView.Load(int3(position, 0));
}

void SegmentSamples(Segment3DVertex input)
{
    SegmentVertex flat;
    flat.Position = input.Position;
    flat.Start = input.Start;
    flat.End = input.End;
    flat.Along = input.Along;
    SegmentMaskPS(flat);
}

// Pass 1 of a line that is not round: its segments.
void SegmentMask3DPS(Segment3DVertex input)
{
    SegmentSamples(input);
}

void SegmentMaskDepth3DPS(Segment3DVertex input)
{
    [branch]
    if (!Hidden(input.Position.xy, NearestDepth(input)))
    {
        SegmentSamples(input);
    }
}

// Pass 4 of a line that is not round, its segments. A straight edge covers half of a pixel or more exactly when the pixel's
// center lies inside it, for a line of at least half a pixel; a narrower line never does.
void SegmentDepth3DPS(Segment3DVertex input, out float depth : SV_DepthGreaterEqual)
{
    depth = NearestDepth(input);
    float2 direction = input.End - input.Start;
    float length = sqrt(dot(direction, direction));
    float2 tangent = length > 1e-6 ? direction / length : float2(1, 0);
    float2 q = input.Position.xy - input.Start;
    float a = dot(q, tangent);
    float c = dot(q, float2(-tangent.y, tangent.x));
    bool inside = false;
    if (IntervalCount == 0)
    {
        inside = InDash(a, c, 0, length, length);
    }
    else
    {
        // The dashes of the point's period and of the two beside it, as SegmentMaskPS takes them for one sample.
        float period = IntervalEnd(IntervalCount - 1);
        float shift = input.Along + DashOffset;
        float k = floor((clamp(a, 0, length) + shift) / period);
        [loop]
        for (int dk = -1; dk <= 1; dk++)
        {
            float base = (k + dk) * period - shift;
            float start = 0;
            [loop]
            for (uint j = 0; j < IntervalCount; j += 2)
            {
                inside = inside || InDash(a, c, base + start, base + IntervalEnd(j), length);
                start = IntervalEnd(j + 1);
            }
        }
    }

    if (!inside || HalfWidth < 0.25)
    {
        discard;
    }
}

// The joins and caps: LineMask.hlsl's pieces, whose unused field holds the depth of their point.
struct Piece3DVertex
{
    PieceVertex Piece;
    nointerpolation float Depth : DEPTH;
};

Piece3DVertex Piece3DVS(uint vertex : SV_VertexID, uint instance : SV_InstanceID)
{
    Piece3DVertex output;
    output.Piece = PieceVS(vertex, instance);
    output.Depth = asfloat(Pieces[PieceStart + instance].Unused);
    output.Piece.Position.z = output.Depth;
    return output;
}

void PieceMask3DPS(Piece3DVertex input)
{
    PieceMaskPS(input.Piece);
}

void PieceMaskDepth3DPS(Piece3DVertex input)
{
    [branch]
    if (!Hidden(input.Piece.Position.xy, input.Depth))
    {
        PieceMaskPS(input.Piece);
    }
}

void PieceDepth3DPS(Piece3DVertex input)
{
    if (HalfWidth < 0.25 || !InPiece(input.Piece.Position.xy - input.Piece.Point, input.Piece))
    {
        discard;
    }
}
