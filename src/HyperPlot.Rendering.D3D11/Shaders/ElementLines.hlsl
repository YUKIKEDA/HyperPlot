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
        float2 s, t;
        PartOf(e, k, s, t);
        float d = k >= Parts ? 1e9 : IntervalCount == 2 ? DashedDistance(p, s, t) : SegmentDistance(p, s, t);
        owner = d < nearest ? k : owner;
        nearest = min(d, nearest);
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
