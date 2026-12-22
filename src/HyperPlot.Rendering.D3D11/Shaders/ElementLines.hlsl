// Lines of their own colors, a layer's elements in one instanced draw (design §5.3 "線分ごとの色", row R3e4). An element is
// a rule's or a segment's line, or an error bar's line and its two caps. Each part gets a quad; the pixel shader finds the
// element's part whose segment lies nearest the pixel center (of equal distances, the earlier part), and only that part's
// quad draws the pixel, once, with the coverage of the element's whole union. So each element reaches each pixel once, and
// the output merger blends the elements in the order of their primitives: the image of drawing each element alone, in
// record order, over the target.
//   ElementPS: round caps, solid or one dash and gap: the R2 formula at the nearest distance. With a dash, each part's
//   distance is the one to its nearest dash, so the owner is the part nearest by the dashed distance (Issue #810's
//   decision 2), and the coverage is the union of the parts' dashes.
//   ElementMaskPS, ElementDashMaskPS: caps that are not round, or more than one dash and gap: R4's 32 samples, each held
//   against every part of the element with its caps and its dashes.
//   ElementPolar*: a polar panel's rules and error bars (Issue #810's decision 8). An element's ends are (θ, ρ) from the
//   center; each part is a radial line or an arc, and the distance to an arc is found by formula. An arc is drawn in up to S
//   sectors, a quad each, and only the owner's sector that holds the pixel's angle (the nearer end's beyond the arc) draws it.
//   SpiralLine*: a polar panel's segments (Issue #810's decisions 3, 10, 11, and 15): each element holds the (θ, ρ) of its
//   ends, and the shaders make the chords of §4.4 from them, a quad a chord; only the chord of its segment nearest the pixel
//   center draws it, so the chords join round and only the segment's ends take the layer's cap.
// Positions are physical pixels of the target, origin at the top left; SV_Position.xy is the pixel center.

cbuffer ElementLines : register(b0)
{
    float2 InverseSize;   // 1 / target size
    uint First;           // the call's first element in Elements
    uint Parts;           // 1, or 3 for error bars with caps
    float HalfWidth;      // r
    uint Cap;             // 0 round, 1 butt, 2 square
    float DashOffset;
    uint IntervalCount;   // 0: solid; else 2 to 8, dash and gap in turn
    float2 CapAxis;       // the direction of an error bar's caps on the target: x, or y when flipped
    float Reach;          // how far a quad reaches past its part: r, or r √2 for square caps, and 1 pixel
    uint Unused;
    float4 Ends[2];       // the ends of the intervals 0 to 7, summed from the pattern's start; the last one used is the period
    float2 Center;        // polar: the panel's center
    float Inner;          // polar: the radii a part is drawn between, r0 and R + 0.25
    float Outer;
    uint Sectors;         // polar: S, the most sectors an arc of the call is drawn in
    uint CapsArcs;        // polar: 1 when an error bar's caps are arcs (theta = x), 0 when radial lines
    uint2 Spiral;         // polar segments: the call's elements and its chords in all
};

struct Element
{
    float2 A;             // a rule's or a segment's first end; an error bar's YMin end
    float2 B;             // the other end; an error bar's YMax end
    float Cap;            // the caps' half length (error bars), 0 otherwise
    uint Color;           // premultiplied RGBA8, R in the low byte
};

StructuredBuffer<Element> Elements : register(t0);

struct PartVertex
{
    float4 Position : SV_Position;
    nointerpolation uint Element : ELEMENT;
    nointerpolation uint Part : PART;
};

float4 ToClip(float2 pixel)
{
    return float4(pixel.x * InverseSize.x * 2 - 1, 1 - pixel.y * InverseSize.y * 2, 0, 1);
}

float IntervalEnd(uint i)
{
    return Ends[(i >> 2) & 1][i & 3];
}

// Part k of an element, from s to t: the line from A to B, then the caps across A and across B along CapAxis.
void PartOf(Element e, uint k, out float2 s, out float2 t)
{
    float2 across = CapAxis * e.Cap;
    float2 middle = k == 2 ? e.B : e.A;
    s = k == 0 ? e.A : middle - across;
    t = k == 0 ? e.B : middle + across;
}

float2 TangentOf(float2 s, float2 t, out float length)
{
    float2 direction = t - s;
    length = sqrt(dot(direction, direction));

    // A part of length 0 runs along the positive x axis (SVG 2 §9.4), as RenderList's dot does.
    return length > 1e-6 ? direction / length : float2(1, 0);
}

// Corners 0..3 of a triangle strip: (0,-1) (0,1) (1,-1) (1,1) in (end, side).
PartVertex ElementVS(uint vertex : SV_VertexID, uint instance : SV_InstanceID)
{
    uint element = instance / Parts;
    uint part = instance - element * Parts;
    float2 s, t;
    PartOf(Elements[First + element], part, s, t);
    float length;
    float2 tangent = TangentOf(s, t, length);
    float2 normal = float2(-tangent.y, tangent.x);
    float side = (vertex & 1) != 0 ? 1 : -1;
    float2 corner = (vertex & 2) != 0 ? t + tangent * Reach : s - tangent * Reach;
    PartVertex output;
    output.Position = ToClip(corner + normal * side * Reach);
    output.Element = First + element;
    output.Part = part;
    return output;
}

float SegmentDistance(float2 p, float2 s, float2 t)
{
    float length;
    float2 tangent = TangentOf(s, t, length);
    float along = clamp(dot(p - s, tangent), 0, length);
    return distance(p, s + tangent * along);
}

// Distance from p to the piece [from, to] of a part, measured along it from s; to < from means no piece.
float PieceDistance(float2 p, float2 s, float2 tangent, float from, float to)
{
    if (to < from)
    {
        return 1e9;
    }

    float along = clamp(dot(p - s, tangent), from, to);
    return distance(p, s + tangent * along);
}

// Distance from p to the nearest dash of one dash and gap laid along the part from 0, as Line.hlsl's: the dash of the
// period of the part's point nearest p, and the next one.
float DashedDistance(float2 p, float2 s, float2 t)
{
    float length;
    float2 tangent = TangentOf(s, t, length);
    float on = IntervalEnd(0);
    float period = IntervalEnd(1);
    float u = clamp(dot(p - s, tangent), 0, length) + DashOffset;
    float first = floor(u / period) * period - DashOffset;
    float second = first + period;
    return min(
        PieceDistance(p, s, tangent, max(first, 0), min(first + on, length)),
        PieceDistance(p, s, tangent, max(second, 0), min(second + on, length)));
}

// The element's part whose segment, or with one dash and gap whose nearest dash, lies nearest p, the earlier of equal
// ones, and its distance.
uint Owner(Element e, float2 p, out float nearest)
{
    nearest = 1e9;
    uint owner = 0;
    [unroll]
    for (uint k = 0; k < 3; k++)
    {
        // Branches, not ?: which evaluates both sides: a rule's pixel then costs one distance, not six (the full-height
        // rules of docs/benchmarks/r3e4-segment-colors.md took twice spike #516's GPU time).
        [branch]
        if (k < Parts)
        {
            float2 s, t;
            PartOf(e, k, s, t);
            float d;
            [branch]
            if (IntervalCount == 2)
            {
                d = DashedDistance(p, s, t);
            }
            else
            {
                d = SegmentDistance(p, s, t);
            }

            owner = d < nearest ? k : owner;
            nearest = min(d, nearest);
        }
    }

    return owner;
}

float4 ColorOf(Element e)
{
    uint c = e.Color;
    return float4(c & 0xFF, (c >> 8) & 0xFF, (c >> 16) & 0xFF, c >> 24) / 255;
}

float4 ElementPS(PartVertex input) : SV_Target
{
    Element e = Elements[input.Element];
    float nearest;
    uint owner = Owner(e, input.Position.xy, nearest);

    // The length of [-r, r] inside the pixel's 1-wide box around the distance (design §5.3): the union's coverage, since
    // the formula does not grow with the distance.
    float coverage = saturate(0.5 + HalfWidth - nearest) - saturate(0.5 - HalfWidth - nearest);
    if (owner != input.Part || coverage <= 0)
    {
        discard;
    }

    return ColorOf(e) * coverage;
}

// Sample i of a pixel: R4's n-rooks pattern, one sample in each of the 32 rows and 32 columns (design §5.3).
float2 SampleAt(uint i)
{
    return float2((i + 0.5) / 32.0, (((13 * i) & 31) + 0.5) / 32.0);
}

// Whether a point at a along a part and c across it lies in the dash [from, to] with its caps at both ends (SVG 2 §13.5.7):
// cut flat for a butt cap, which draws nothing of a dash of length 0; half a width past the end for a square cap; a disk
// for a round one.
bool InDash(float a, float c, float from, float to)
{
    bool square = Cap == 2;
    float low = from - (square ? HalfWidth : 0);
    float high = to + (square ? HalfWidth : 0);
    bool box = abs(c) <= HalfWidth && a >= low && a <= high && (Cap != 1 || to > from);
    float r2 = HalfWidth * HalfWidth;
    bool disks = Cap == 0 && (dot(float2(a - from, c), float2(a - from, c)) <= r2 || dot(float2(a - to, c), float2(a - to, c)) <= r2);
    return box || disks;
}

// The pixel's owner check of the sampled shaders: a pixel whose center lies farther than every sample's reach of the
// element, or that another part owns, is left.
uint OwnedSampled(PartVertex input, Element e)
{
    float nearest;
    uint owner = Owner(e, input.Position.xy, nearest);
    float far = HalfWidth * (Cap == 2 ? 1.4143 : 1) + 0.7072;
    if (owner != input.Part || nearest > far)
    {
        discard;
    }

    return owner;
}

float4 ElementMaskPS(PartVertex input) : SV_Target
{
    Element e = Elements[input.Element];
    OwnedSampled(input, e);
    float2 corner = floor(input.Position.xy);
    uint count = 0;
    [loop]
    for (uint i = 0; i < 32; i++)
    {
        float2 q = corner + SampleAt(i);
        bool inside = false;
        [unroll]
        for (uint k = 0; k < 3; k++)
        {
            float2 s, t;
            PartOf(e, k, s, t);
            float length;
            float2 tangent = TangentOf(s, t, length);
            float2 v = q - s;
            inside = inside || (k < Parts && InDash(dot(v, tangent), dot(v, float2(-tangent.y, tangent.x)), 0, length));
        }

        count += inside ? 1 : 0;
    }

    if (count == 0)
    {
        discard;
    }

    return ColorOf(e) * (count / 32.0);
}

// Whether a point at a along a part of a length and c across it lies in one of the dashes laid along the part from 0, as
// LineMask.hlsl's way for many dashes: the dashes of the point's own period and of the two beside it.
bool InDashes(float a, float c, float length)
{
    float period = IntervalEnd(IntervalCount - 1);
    float k = floor((clamp(a, 0, length) + DashOffset) / period);
    bool inside = false;
    [loop]
    for (int dk = -1; dk <= 1; dk++)
    {
        float base = (k + dk) * period - DashOffset;
        float start = 0;
        [loop]
        for (uint j = 0; j < IntervalCount; j += 2)
        {
            float from = base + start;
            float to = base + IntervalEnd(j);
            start = IntervalEnd(j + 1);

            // A dash that only touches the part's start from before it, or its end from past it, is not the part's.
            bool off = to < 0 || from > length || (to == 0 && from < 0) || (from == length && to > length);
            inside = inside || (!off && InDash(a, c, max(from, 0), min(to, length)));
        }
    }

    return inside;
}

float4 ElementDashMaskPS(PartVertex input) : SV_Target
{
    Element e = Elements[input.Element];
    OwnedSampled(input, e);
    float2 corner = floor(input.Position.xy);
    uint count = 0;
    [loop]
    for (uint i = 0; i < 32; i++)
    {
        float2 q = corner + SampleAt(i);
        bool inside = false;
        [loop]
        for (uint k = 0; k < Parts; k++)
        {
            float2 s, t;
            PartOf(e, k, s, t);
            float length;
            float2 tangent = TangentOf(s, t, length);
            float2 v = q - s;
            inside = inside || InDashes(dot(v, tangent), dot(v, float2(-tangent.y, tangent.x)), length);
        }

        count += inside ? 1 : 0;
    }

    if (count == 0)
    {
        discard;
    }

    return ColorOf(e) * (count / 32.0);
}


// ---- Polar panels (design §5.3 "polar", Issue #810's decisions 3 and 8 to 10) --------------------------------------------

static const float Pi = 3.14159265;
static const float TwoPi = 6.28318531;

// One part of a polar element: a radial line from s to t on the target, cut to the radii [Inner, Outer], or the arc at rho
// from the angle start through span radians in the direction dir. An arc whose radius lies outside the radii, or a radial
// line wholly outside them, is not valid and draws nothing.
struct PolarPart
{
    bool Valid;
    bool Arc;
    float2 S;
    float2 T;
    float Rho;
    float Start;
    float Dir;
    float Span;
};

// (sin x, cos x) good to a few float steps: x less the nearest multiple of π/2 in three parts (Cody and Waite), then the
// series on [−π/4, π/4], as LineMask.hlsl's. WARP's own sin and cos moved a spiral's dash end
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

float2 PolarPoint(float theta, float rho)
{
    float2 v = SinCos(theta);
    return Center + rho * float2(v.x, -v.y);
}

PolarPart Radial(float theta, float r0, float r1)
{
    PolarPart q = (PolarPart)0;
    float low = max(min(r0, r1), Inner);
    float high = min(max(r0, r1), Outer);
    q.Valid = low <= high;
    q.Arc = false;
    q.S = PolarPoint(theta, r0 <= r1 ? low : high);
    q.T = PolarPoint(theta, r0 <= r1 ? high : low);
    return q;
}

PolarPart Arc(float rho, float t0, float t1)
{
    PolarPart q = (PolarPart)0;
    q.Valid = rho >= Inner && rho <= Outer;
    q.Arc = true;
    q.Rho = rho;
    q.Start = t0;
    q.Dir = t1 < t0 ? -1 : 1;
    q.Span = min(abs(t1 - t0), TwoPi);
    return q;
}

// Part k of a polar element: the line from A to B, a radial line when their angles are equal and else the arc at A's
// radius; then the caps at A and at B, arcs of the caps' half angle (theta = x) or radial lines of their half length.
PolarPart PolarPartOf(Element e, uint k)
{
    float2 end = k == 2 ? e.B : e.A;
    bool radial = k == 0 ? e.A.x == e.B.x : CapsArcs == 0;
    float theta = k == 0 ? e.A.x : end.x;
    float r0 = k == 0 ? e.A.y : end.y - e.Cap;
    float r1 = k == 0 ? e.B.y : end.y + e.Cap;
    float t0 = k == 0 ? e.A.x : end.x - e.Cap;
    float t1 = k == 0 ? e.B.x : end.x + e.Cap;
    PolarPart q = Arc(end.y, t0, t1);
    if (radial)
    {
        q = Radial(theta, r0, r1);
    }

    return q;
}

// The sectors an arc is drawn in: §4.4's count with Δr = 0, ⌈√(ρ Δθ² / (8ε))⌉ with ε = 0.25, at most S.
uint SectorsOf(PolarPart q)
{
    return clamp((uint)ceil(sqrt(abs(q.Rho) * q.Span * q.Span / 2)), 1, Sectors);
}

// The angle of p along an arc from its start, in its direction, in the turn centered on the arc's middle: below 0 before
// the start, past the span after the end.
float RelativeAngle(PolarPart q, float2 p)
{
    float2 v = p - Center;
    float rel = q.Dir * (atan2(v.x, -v.y) - q.Start);
    float low = q.Span * 0.5 - Pi;
    return rel - TwoPi * floor((rel - low) / TwoPi);
}

float2 ArcPoint(PolarPart q, float rel)
{
    return PolarPoint(q.Start + q.Dir * rel, q.Rho);
}

// Distance from p, at the relative angle rel, to the piece of an arc between the relative angles from and to: to its
// radius inside them, to the nearer end outside. to < from means no piece.
float ArcPieceDistance(PolarPart q, float2 p, float rel, float from, float to)
{
    if (to < from)
    {
        return 1e9;
    }

    if (rel >= from && rel <= to)
    {
        return abs(distance(p, Center) - q.Rho);
    }

    return min(distance(p, ArcPoint(q, from)), distance(p, ArcPoint(q, to)));
}

// Distance from p to the nearest dash of one dash and gap laid along an arc from its start, measured in arc length.
float ArcDashedDistance(PolarPart q, float2 p, float rel)
{
    float length = q.Rho * q.Span;
    float scale = 1 / max(q.Rho, 1e-6);
    float on = IntervalEnd(0);
    float period = IntervalEnd(1);
    float u = clamp(rel * q.Rho, 0, length) + DashOffset;
    float first = floor(u / period) * period - DashOffset;
    float second = first + period;
    return min(
        ArcPieceDistance(q, p, rel, max(first, 0) * scale, min(first + on, length) * scale),
        ArcPieceDistance(q, p, rel, max(second, 0) * scale, min(second + on, length) * scale));
}

// The distance from p to a polar part, to its nearest dash with one dash and gap; 1e9 when it draws nothing.
float PolarDistance(PolarPart q, float2 p)
{
    if (!q.Valid)
    {
        return 1e9;
    }

    if (q.Arc)
    {
        float rel = RelativeAngle(q, p);
        if (IntervalCount != 2)
        {
            return ArcPieceDistance(q, p, rel, 0, q.Span);
        }

        // An arc of more than half a turn comes near its own start from past its end, and its end from before its start:
        // the dashes there are measured from the angle a turn away too.
        float d = ArcDashedDistance(q, p, rel);
        if (q.Span > Pi)
        {
            d = min(d, min(ArcDashedDistance(q, p, rel - TwoPi), ArcDashedDistance(q, p, rel + TwoPi)));
        }

        return d;
    }

    return IntervalCount == 2 ? DashedDistance(p, q.S, q.T) : SegmentDistance(p, q.S, q.T);
}

struct PolarVertex
{
    float4 Position : SV_Position;
    nointerpolation uint Element : ELEMENT;
    nointerpolation uint Part : PART;
    nointerpolation uint Sector : SECTOR;
};

// Instance i is element i / (Parts S), part (i / S) mod Parts, sector i mod S. A radial part draws its quad at sector 0;
// an arc part one quad a sector, around the ring of its sector widened by the reach, and its end sectors around its ends'
// disks too; a sector past the part's count, or a part that is not valid, is a quad of no area.
PolarVertex ElementPolarVS(uint vertex : SV_VertexID, uint instance : SV_InstanceID)
{
    uint per = Parts * Sectors;
    uint element = instance / per;
    uint rest = instance - element * per;
    uint part = rest / Sectors;
    uint sector = rest - part * Sectors;
    PolarPart q = PolarPartOf(Elements[First + element], part);
    float side = (vertex & 1) != 0 ? 1 : -1;
    bool far = (vertex & 2) != 0;
    float2 corner = float2(-1e6, -1e6);
    if (q.Valid && !q.Arc && sector == 0)
    {
        float length;
        float2 tangent = TangentOf(q.S, q.T, length);
        float2 normal = float2(-tangent.y, tangent.x);
        corner = (far ? q.T + tangent * Reach : q.S - tangent * Reach) + normal * side * Reach;
    }
    else if (q.Valid && q.Arc && sector < SectorsOf(q))
    {
        float step = q.Span / SectorsOf(q);
        float half = step * 0.5;
        if (step >= Pi)
        {
            corner = Center + float2(side, far ? 1 : -1) * (q.Rho + Reach);
        }
        else
        {
            float middle = q.Start + q.Dir * (sector + 0.5) * step;
            float2 out_ = float2(sin(middle), -cos(middle));
            float2 along = float2(cos(middle), sin(middle));
            float radial = far ? q.Rho + Reach : q.Rho * cos(half) - Reach;
            corner = Center + out_ * radial + along * side * ((q.Rho + Reach) * sin(half) + Reach);
        }
    }

    PolarVertex output;
    output.Position = ToClip(corner);
    output.Element = First + element;
    output.Part = part;
    output.Sector = sector;
    return output;
}

// The element's part nearest p by the polar distances, the earlier of equal ones, its distance, and the sector of it that
// holds p: the one of p's angle on an arc (the nearer end's beyond it), 0 on a radial line.
uint PolarOwner(Element e, float2 p, out float nearest, out uint sector)
{
    nearest = 1e9;
    uint owner = 0;
    [unroll]
    for (uint k = 0; k < 3; k++)
    {
        [branch]
        if (k < Parts)
        {
            float d = PolarDistance(PolarPartOf(e, k), p);
            owner = d < nearest ? k : owner;
            nearest = min(d, nearest);
        }
    }

    PolarPart q = PolarPartOf(e, owner);
    sector = 0;
    if (q.Arc)
    {
        uint n = SectorsOf(q);
        float rel = clamp(RelativeAngle(q, p), 0, q.Span);
        sector = min((uint)(rel / (q.Span / n)), n - 1);
    }

    return owner;
}

float4 ElementPolarPS(PolarVertex input) : SV_Target
{
    Element e = Elements[input.Element];
    float nearest;
    uint sector;
    uint owner = PolarOwner(e, input.Position.xy, nearest, sector);
    float coverage = saturate(0.5 + HalfWidth - nearest) - saturate(0.5 - HalfWidth - nearest);
    if (owner != input.Part || sector != input.Sector || coverage <= 0)
    {
        discard;
    }

    return ColorOf(e) * coverage;
}

// A sample's place along a polar part and across it, and the part's length: on a radial line as on the target, on an arc
// (ρ (θq − θ0), ρq − ρ) and ρ times the span (design §5.3 "丸でない端と 3 区間以上の破線").
void PolarSampleOf(PolarPart q, float2 sample, out float a, out float c, out float length)
{
    if (q.Arc)
    {
        a = q.Rho * RelativeAngle(q, sample);
        c = distance(sample, Center) - q.Rho;
        length = q.Rho * q.Span;
        return;
    }

    float2 tangent = TangentOf(q.S, q.T, length);
    float2 v = sample - q.S;
    a = dot(v, tangent);
    c = dot(v, float2(-tangent.y, tangent.x));
}

void OwnedPolarSampled(PolarVertex input, Element e)
{
    float nearest;
    uint sector;
    uint owner = PolarOwner(e, input.Position.xy, nearest, sector);
    float far = HalfWidth * (Cap == 2 ? 1.4143 : 1) + 0.7072;
    if (owner != input.Part || sector != input.Sector || nearest > far)
    {
        discard;
    }
}

float4 ElementPolarMaskPS(PolarVertex input) : SV_Target
{
    Element e = Elements[input.Element];
    OwnedPolarSampled(input, e);
    float2 corner = floor(input.Position.xy);
    uint count = 0;
    [loop]
    for (uint i = 0; i < 32; i++)
    {
        float2 sample = corner + SampleAt(i);
        bool inside = false;
        [unroll]
        for (uint k = 0; k < 3; k++)
        {
            PolarPart q = PolarPartOf(e, k);
            float a, c, length;
            PolarSampleOf(q, sample, a, c, length);
            float turn = q.Arc && q.Span > Pi ? TwoPi * q.Rho : 0;
            inside = inside || (k < Parts && q.Valid && (InDash(a, c, 0, length) || (turn > 0 && (InDash(a - turn, c, 0, length) || InDash(a + turn, c, 0, length)))));
        }

        count += inside ? 1 : 0;
    }

    if (count == 0)
    {
        discard;
    }

    return ColorOf(e) * (count / 32.0);
}

float4 ElementPolarDashMaskPS(PolarVertex input) : SV_Target
{
    Element e = Elements[input.Element];
    OwnedPolarSampled(input, e);
    float2 corner = floor(input.Position.xy);
    uint count = 0;
    [loop]
    for (uint i = 0; i < 32; i++)
    {
        float2 sample = corner + SampleAt(i);
        bool inside = false;
        [loop]
        for (uint k = 0; k < Parts; k++)
        {
            PolarPart q = PolarPartOf(e, k);
            float a, c, length;
            PolarSampleOf(q, sample, a, c, length);
            float turn = q.Arc && q.Span > Pi ? TwoPi * q.Rho : 0;
            inside = inside || (q.Valid && (InDashes(a, c, length) || (turn > 0 && (InDashes(a - turn, c, length) || InDashes(a + turn, c, length)))));
        }

        count += inside ? 1 : 0;
    }

    if (count == 0)
    {
        discard;
    }

    return ColorOf(e) * (count / 32.0);
}


// ---- A polar panel's segments, the shader's chords (design §5.3 "らせんの segment", Issue #810's decisions 3, 10, 11, 15) ----
// An element's ends are (θ, ρ) from the center, and its Cap holds the bits of its first chord's number among the call's
// chords: chord k of a segment of n is the line between the points at k / n and (k + 1) / n of the linear map from A to B.
// Instance i is chord i of the call, a quad around it widened by the reach; only the chord of its segment nearest the pixel
// center draws it, so the chords join round and only the segment's ends take the layer's cap.

struct ChordVertex
{
    float4 Position : SV_Position;
    nointerpolation uint Element : ELEMENT;
    nointerpolation uint Chord : CHORD;
    nointerpolation uint Count : COUNT;
};

// The number of element j's first chord among the call's, j from 0; the call's chords in all for j past its last element.
uint ChordStart(uint j)
{
    return j < Spiral.x ? asuint(Elements[First + j].Cap) : Spiral.y;
}

float2 ChordPoint(Element e, uint k, uint n)
{
    float t = (float)k / n;
    return PolarPoint(lerp(e.A.x, e.B.x, t), lerp(e.A.y, e.B.y, t));
}

ChordVertex SpiralLineVS(uint vertex : SV_VertexID, uint instance : SV_InstanceID)
{
    // The element of chord i: the last whose first chord is not past i.
    uint low = 0;
    uint high = Spiral.x - 1;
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
    Element e = Elements[First + low];
    float2 s = ChordPoint(e, k, n);
    float2 t = ChordPoint(e, k + 1, n);
    float length;
    float2 tangent = TangentOf(s, t, length);
    float2 normal = float2(-tangent.y, tangent.x);
    float side = (vertex & 1) != 0 ? 1 : -1;
    float2 corner = (vertex & 2) != 0 ? t + tangent * Reach : s - tangent * Reach;
    ChordVertex output;
    output.Position = ToClip(corner + normal * side * Reach);
    output.Element = First + low;
    output.Chord = k;
    output.Count = n;
    return output;
}

// Distance from p to the nearest dash of one dash and gap laid along the segment's chords from 0, on the chord that starts
// at along: as DashedDistance, its pattern shifted by along.
float ChordDashedDistance(float2 p, float2 s, float2 t, float along)
{
    float length;
    float2 tangent = TangentOf(s, t, length);
    float on = IntervalEnd(0);
    float period = IntervalEnd(1);
    float u = clamp(dot(p - s, tangent), 0, length) + along + DashOffset;
    float first = floor(u / period) * period - DashOffset - along;
    float second = first + period;
    return min(
        PieceDistance(p, s, tangent, max(first, 0), min(first + on, length)),
        PieceDistance(p, s, tangent, max(second, 0), min(second + on, length)));
}

// asinh(z) / z, 1 at 0.
float Asinhc(float z)
{
    float a = abs(z);
    return a < 1e-3 ? 1 - z * z / 6 : log(a + sqrt(a * a + 1)) / a;
}

// The length along a segment's chords from its start to chord k's start, in closed form, as LineMask.hlsl's ChordAlong:
// chord i of n is sqrt(p² + (s m_i)²) long, m_i its middle radius, s = 2 sin(δ / 2) for the angle step δ, and
// p = d √(1 − s² / 4) for the radius step d; the sum is the integral over m with the Euler–Maclaurin term.
// A segment of at most this many chords is looked at whole: its loop costs less than the ranges (Issue #810 Decision 20).
static const uint FewChords = 8;

float ChordAlong(Element e, uint n, uint k)
{
    float rho0 = e.A.y;
    float d = (e.B.y - rho0) / n;
    float sv = 2 * SinCos(abs(e.B.x - e.A.x) / (2 * n)).x;
    float p = abs(d) * sqrt(max(1 - sv * sv / 4, 0));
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
    return first + second - d * sv * (slope1 - slope0) / 24;
}

// The chords of a segment that can lie within a reach of a pixel p, as ranges of k, so that a pixel looks at the chords
// near it and not at all n (Issue #810 Decision 20). Chord k joins the points of angle θ_k = θA + k δ and θ_(k+1), δ the
// angle step wrapped to [−π, π] (the points stay the same). For |δ| < π its points lie at angles between θ_k and θ_(k+1),
// and at radii from c min(ρ_k, ρ_(k+1)), c = cos(δ / 2), to max(ρ_k, ρ_(k+1)): the chord of the smaller radius bounds it
// from inside. A point within the reach of p lies within asin(reach / ρp) of p's angle (at any angle when ρp is not past
// the reach) and within the reach of ρp. Both are linear in k: the radii give one range of k, the angles one range a turn.
// Angles are mirrored when δ < 0. Every range is widened by a chord or two against float rounding.
struct ChordRanges
{
    int Low;              // the first and last chord the radii allow
    int High;
    float Start;          // θA, mirrored when δ < 0
    float Step;           // |δ|
    float Angle;          // p's angle, mirrored when δ < 0
    float Spread;         // asin(reach / ρp), or π
    int FirstTurn;        // the turns m whose angles Angle ± Spread + 2π m can meet chords Low to High
    int LastTurn;
};

ChordRanges RangesOf(Element e, uint n, float2 p, float reach)
{
    ChordRanges r;
    if (n <= FewChords)
    {
        // Step 0 makes TurnRange keep Low to High: every chord, once.
        r.Low = 0;
        r.High = (int)n - 1;
        r.Start = 0;
        r.Step = 0;
        r.Angle = 0;
        r.Spread = Pi;
        r.FirstTurn = 0;
        r.LastTurn = 0;
        return r;
    }

    float2 v = p - Center;
    float rp = length(v);
    float delta = (e.B.x - e.A.x) / n;
    delta -= TwoPi * round(delta / TwoPi);
    float sign = delta < 0 ? -1 : 1;
    r.Start = sign * e.A.x;
    r.Step = abs(delta);
    r.Angle = sign * atan2(v.x, -v.y);
    r.Spread = rp > reach ? asin(reach / rp) + 1e-4 : Pi;

    // Rising radii: ρ_(k+1) ≥ inner and c ρ_k ≤ outer. Falling: ρ_k ≥ inner and c ρ_(k+1) ≤ outer.
    float rho0 = e.A.y;
    float d = (e.B.y - rho0) / n;
    float c = SinCos(r.Step / 2).y;
    float inner = rp - reach;
    float outer = rp + reach;
    float low = 0;
    float high = n - 1.0;
    if (abs(d) > 1e-9)
    {
        float a = (inner - rho0) / d;
        float b = c > 1e-6 ? (outer / c - rho0) / d : (d > 0 ? 1e9 : -1e9);
        low = d > 0 ? max(low, floor(a) - 2) : max(low, floor(b) - 2);
        high = d > 0 ? min(high, ceil(b) + 1) : min(high, ceil(a) + 1);
    }
    else if (rho0 < inner - 1e-3 || c * rho0 > outer + 1e-3)
    {
        high = -1;
    }

    r.Low = (int)low;
    r.High = (int)max(high, -1);
    if (r.Step < 1e-7)
    {
        // Every chord lies at one angle (a radial segment): all of the radii's range, or none.
        float off = r.Angle - r.Start;
        off -= TwoPi * round(off / TwoPi);
        r.FirstTurn = 0;
        r.LastTurn = abs(off) <= r.Spread ? 0 : -1;
        return r;
    }

    float from = r.Start + r.Low * r.Step;
    float to = r.Start + (r.High + 1) * r.Step;
    r.FirstTurn = (int)ceil((from - r.Angle - r.Spread) / TwoPi) - 1;
    r.LastTurn = (int)floor((to - r.Angle + r.Spread) / TwoPi) + 1;
    return r;
}

// The chords of turn m within the ranges: first to last, none when last < first.
void TurnRange(ChordRanges r, int m, out int first, out int last)
{
    first = r.Low;
    last = r.High;
    if (r.Step >= 1e-7)
    {
        float middle = r.Angle + TwoPi * m;
        first = max(first, (int)floor((middle - r.Spread - r.Start) / r.Step) - 1);
        last = min(last, (int)ceil((middle + r.Spread - r.Start) / r.Step) + 1);
    }
}

// The length along to chord first of a pixel's run of chords, whose own lengths are then added chord by chord: 0 for the
// first chord, else the closed form. A segment of a few chords is looked at from chord 0, so that its length along is the
// sum of its chords however coarse they are; the closed form holds for chords as fine as PolarMap's (see the design).
float AlongTo(Element e, uint n, int first)
{
    float along = 0;
    [branch]
    if (IntervalCount != 0 && first > 0)
    {
        along = ChordAlong(e, n, (uint)first);
    }

    return along;
}

// The segment's chord nearest p (with one dash and gap, nearest by its dashes), the earlier of equal ones, and its
// distance, among the chords within the reach of p: a chord farther off is the owner only when none is within the reach,
// and then the pixel is not drawn either way. The length along comes from the closed form up to the first chord of each run
// of chords, and from the sum of the chords' own lengths after it.
uint ChordOwner(Element e, uint n, float2 p, float reach, out float nearest)
{
    nearest = 1e9;
    uint owner = 0;
    ChordRanges r = RangesOf(e, n, p, reach);
    [loop]
    for (int m = r.FirstTurn; m <= r.LastTurn; m++)
    {
        int first, last;
        TurnRange(r, m, first, last);
        float2 s = ChordPoint(e, (uint)first, n);
        float along = AlongTo(e, n, first);
        [loop]
        for (int k = first; k <= last; k++)
        {
            float2 t = ChordPoint(e, (uint)k + 1, n);
            float d;
            [branch]
            if (IntervalCount == 2)
            {
                d = ChordDashedDistance(p, s, t, along);
            }
            else
            {
                d = SegmentDistance(p, s, t);
            }

            bool better = d < nearest || (d == nearest && (uint)k < owner);
            owner = better ? (uint)k : owner;
            nearest = min(d, nearest);
            along += distance(s, t);
            s = t;
        }
    }

    return owner;
}

float4 SpiralLinePS(ChordVertex input) : SV_Target
{
    Element e = Elements[input.Element];
    float nearest;
    uint owner = ChordOwner(e, input.Count, input.Position.xy, HalfWidth + 0.5 + 1e-3, nearest);
    float coverage = saturate(0.5 + HalfWidth - nearest) - saturate(0.5 - HalfWidth - nearest);
    if (owner != input.Chord || coverage <= 0)
    {
        discard;
    }

    return ColorOf(e) * coverage;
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

float4 SpiralLineMaskPS(ChordVertex input) : SV_Target
{
    Element e = Elements[input.Element];
    uint n = input.Count;
    float far = HalfWidth * (Cap == 2 ? 1.4143 : 1) + 0.7072;
    float nearest;
    uint owner = ChordOwner(e, n, input.Position.xy, far + 1e-3, nearest);
    if (owner != input.Chord || nearest > far)
    {
        discard;
    }

    // Chord by chord, among those within the reach, the samples of the pixel it covers: a chord farther off covers none.
    float2 corner = floor(input.Position.xy);
    uint bits = 0;
    ChordRanges r = RangesOf(e, n, input.Position.xy, far + 1e-3);
    [loop]
    for (int m = r.FirstTurn; m <= r.LastTurn && bits != 0xFFFFFFFFu; m++)
    {
        int first, last;
        TurnRange(r, m, first, last);
        float2 previous = first > 0 ? ChordPoint(e, (uint)first - 1, n) : float2(0, 0);
        float2 s = ChordPoint(e, (uint)first, n);
        float along = AlongTo(e, n, first);
        [loop]
        for (int k = first; k <= last && bits != 0xFFFFFFFFu; k++)
        {
            float2 t = ChordPoint(e, (uint)k + 1, n);
            float length;
            float2 tangent = TangentOf(s, t, length);
            float2 normal = float2(-tangent.y, tangent.x);
            float ignored;
            float2 back = TangentOf(previous, s, ignored);
            float2 before = float2(dot(back, tangent), dot(back, normal));
            [loop]
            for (uint i = 0; i < 32; i++)
            {
                float2 v = corner + SampleAt(i) - s;
                bool inside = (bits & (1u << i)) == 0 && InChord(dot(v, tangent), dot(v, normal), length, along, k == 0, (uint)k == n - 1, before);
                bits |= inside ? (1u << i) : 0u;
            }

            previous = s;
            s = t;
            along += length;
        }
    }

    if (bits == 0)
    {
        discard;
    }

    return ColorOf(e) * (countbits(bits) / 32.0);
}
