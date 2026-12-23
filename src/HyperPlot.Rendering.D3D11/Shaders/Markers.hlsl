// Point markers (design §5.1, rows R3a and R3f). One quad per marker: MarkerVS makes it from SV_VertexID over the marker's box
// widened outward to whole pixels, and MarkerPS covers each pixel by the marker's shape and multiplies the premultiplied
// color by the coverage. Positions and sizes are physical pixels of the target, origin at the top left; SV_Position.xy is
// the pixel center, so the pixel's top left is SV_Position.xy − 0.5.

cbuffer Markers : register(b0)
{
    float2 InverseSize;   // 1 / target size
    uint First;           // the step's first record in Instances
    uint Unused;
};

struct Marker
{
    float2 Center;
    float Size;           // the diameter: the side of the box every shape fits in
    uint Kind;            // the shape in the low 8 bits (0 disc, 1 square, 2 cross, 3 triangle, 4 diamond, 5 x); the stroke of a
                          // cross or an x above them, in 1/16 pixel
    float4 Color;         // premultiplied, 0..1
};

StructuredBuffer<Marker> Instances : register(t0);

struct MarkerVertex
{
    float4 Position : SV_Position;
    nointerpolation float2 Center : CENTER;
    nointerpolation float2 Extent : EXTENT;   // the half size, and half the stroke of a cross or an x
    nointerpolation uint Shape : SHAPE;
    nointerpolation float4 Color : COLOR;
};

// Corners 0..3 of a triangle strip: (0,0) (0,1) (1,0) (1,1) in (x, y) of the widened box.
MarkerVertex MarkerVS(uint vertex : SV_VertexID, uint instance : SV_InstanceID)
{
    Marker marker = Instances[First + instance];
    float radius = marker.Size * 0.5;

    // Half a pixel more than the shape: the disc's edge is half a pixel wide.
    float2 low = floor(marker.Center - radius - 0.5);
    float2 high = ceil(marker.Center + radius + 0.5);
    float2 corner = float2((vertex & 2) != 0 ? high.x : low.x, (vertex & 1) != 0 ? high.y : low.y);
    MarkerVertex output;
    output.Position = float4(corner.x * InverseSize.x * 2 - 1, 1 - corner.y * InverseSize.y * 2, 0, 1);
    output.Center = marker.Center;
    output.Extent = float2(radius, (marker.Kind >> 8) * (0.5 / 16.0));
    output.Shape = marker.Kind & 0xFF;
    output.Color = marker.Color;
    return output;
}

// The area the pixel [pixel, pixel + 1) shares with the box around the center with the given half sizes.
float BoxCoverage(float2 pixel, float2 center, float2 halfSize)
{
    float2 overlap = saturate(min(pixel + 1, center + halfSize) - max(pixel, center - halfSize));
    return overlap.x * overlap.y;
}

// The share of the pixel whose center is at position that a marker covers (design §5.1 "形", "行 R3f の形"): the shape
// fits in the box of the half size radius around center, and stroke is half the stroke of a cross or an x.
float ShapeCoverage(uint shape, float2 position, float2 center, float radius, float stroke)
{
    if (shape == 0)
    {
        // A disc: the edge crosses a pixel in a band half a pixel to each side of the radius.
        return saturate(radius + 0.5 - length(position - center));
    }

    float2 pixel = floor(position);
    if (shape == 1)
    {
        return BoxCoverage(pixel, center, float2(radius, radius));
    }

    if (shape == 2)
    {
        // A cross: the two bars, less the square they share.
        return BoxCoverage(pixel, center, float2(radius, stroke))
            + BoxCoverage(pixel, center, float2(stroke, radius))
            - BoxCoverage(pixel, center, float2(stroke, stroke));
    }

    float2 from = position - center;

    // How far the pixel's center lies outside the box. A sharp corner's sides alone would cover pixels past the corner,
    // beyond the marker's quad: the box's sides end the shape there.
    float box = max(abs(from.x), abs(from.y)) - radius;
    if (shape == 3)
    {
        // A triangle that points up: its apex at the middle of the box's top side, its base the box's bottom side. The
        // signed distance to the nearest of the two slanted sides, whose slope is 2, and of the box.
        float outside = max(box, (2 * abs(from.x) - (from.y + radius)) * 0.4472135955);
        return saturate(0.5 - outside);
    }

    if (shape == 4)
    {
        // A diamond: its corners at the middles of the box's sides.
        return saturate(0.5 - max(box, (abs(from.x) + abs(from.y) - radius) * 0.7071067812));
    }

    // An x: the bands along the box's two diagonals, cut by the box.
    float down = saturate(0.5 - (abs(from.x - from.y) * 0.7071067812 - stroke));
    float up = saturate(0.5 - (abs(from.x + from.y) * 0.7071067812 - stroke));
    return max(down, up) * BoxCoverage(pixel, center, float2(radius, radius));
}

float4 MarkerPS(MarkerVertex input) : SV_Target
{
    return input.Color * ShapeCoverage(input.Shape, input.Position.xy, input.Center, input.Extent.x, input.Extent.y);
}

// Resident markers (design §5.5.2 "GPU での写し方と精度", row R3a): the points stay on the GPU, each as its position in its
// cell in units of 2^-32 of the cell's extent and the cell's number. A cell's record gives, for this frame, a base position
// in the cell, the pixel of the base, and the pixels of one unit. The distance from the base is taken in integers before
// it becomes a float: the points of a view lie within a screen of the base, so the float holds it exactly enough at any zoom.

cbuffer ResidentMarkers : register(b1)
{
    float2 ResidentInverseSize;   // 1 / target size
    uint ResidentCells;           // where the part's cells begin in Cells
    uint ResidentHighlight;       // the number of the region whose outside the run fades: its index in Highlights plus 1; 0 for none
    float ResidentSize;           // the markers' size
    uint ResidentKind;            // as Marker.Kind
    uint ResidentSwap;            // not 0 when x runs down the target: a flipped plot
    uint ResidentFirst;           // the run's first point in the page: an instance is a point counted from it
    float4 ResidentColor;         // premultiplied, 0..1
    float2 ResidentClampLow;      // the least and the greatest pixel of a center on each of the data's axes
    float2 ResidentClampHigh;

    // A polar run's circle (design §5.5.2 "索引の道の polar", row R3e2): PolarMarkerVS reads these, ResidentMarkerVS does not.
    float2 PolarCenter;           // the circle's center, physical pixels of the target
    float PolarInner;             // r0, physical pixels
    float PolarOuter;             // R − r0 + OuterTolerance: the greatest radius pixel drawn
    float PolarSigma;             // 1 clockwise, −1 otherwise
    float PolarTurn;              // 2π / L: the radians of an angle pixel
    float PolarInverseLength;     // 1 / L
    uint PolarLength;             // L
    uint PolarThetaIsY;           // not 0 when y is the angle
    uint PolarTurns;              // where the part's cells' turns begin in Turns
};

struct ResidentPoint
{
    uint X;
    uint Y;
    uint Cell;
};

struct ResidentCell
{
    uint2 Base;
    float2 Pixel;
    float2 Scale;
};

StructuredBuffer<ResidentPoint> Points : register(t1);
StructuredBuffer<ResidentCell> Cells : register(t2);

// The regions of the selections the frame's highlights keep (design §6.4 "生の点の強調", row R3c): as HighlightRegion in Core,
// and as Image.hlsl has them. A box of the target's pixels, its ends included; a lasso's mask of a bit a pixel over it, a
// row of MaskStride words after another from MaskFirst, whose bit i of a word is the pixel of its column i to the right.
struct HighlightRegion
{
    float4 Box;
    int2 MaskOrigin;
    uint MaskFirst;
    uint MaskStride;          // 0 for a region of no mask
};

StructuredBuffer<HighlightRegion> Highlights : register(t3);
StructuredBuffer<uint> HighlightMasks : register(t4);

// The share of its opacity a marker outside the region keeps (Issue #471 Decision 12).
static const float Faded = 0.2;

// Whether a point of the target lies in a region, as RenderList.Holds judges it; true for the number 0, no region.
bool Holds(uint number, float2 position)
{
    if (number == 0)
    {
        return true;
    }

    HighlightRegion region = Highlights[number - 1];
    if (!(all(position >= region.Box.xy) && all(position <= region.Box.zw)))
    {
        return false;
    }

    if (region.MaskStride == 0)
    {
        return true;
    }

    uint2 at = (uint2)(int2(floor(position)) - region.MaskOrigin);
    uint word = HighlightMasks[region.MaskFirst + at.y * region.MaskStride + (at.x >> 5)];
    return ((word >> (at.x & 31)) & 1) != 0;
}

// The signed distance of two unsigned positions, taken in integers before the conversion.
float UnitsFrom(uint position, uint base)
{
    return position >= base ? (float)(position - base) : -(float)(base - position);
}

// A run has one look, so the size, the shape, and the color reach the pixel shader from the run's constants, not through
// every vertex: a frame of 1e7 points has 4 × 10^7 vertices, and with the look carried by each vertex its GPU time was
// 12.8 ms where it is 7.3 ms without (discs of 2 pixels, the whole view; Issue #438). The one thing a marker has of its own,
// the share of its opacity a selection's highlight leaves it (row R3c), rides in the depth, which only the pixel shader of a
// run with a highlight reads.
struct ResidentVertex
{
    float4 Position : SV_Position;
    nointerpolation float2 Center : CENTER;
};

ResidentVertex ResidentMarkerVS(uint vertex : SV_VertexID, uint instance : SV_InstanceID)
{
    ResidentPoint p = Points[ResidentFirst + instance];
    ResidentCell cell = Cells[ResidentCells + p.Cell];
    float2 along = cell.Pixel + float2(UnitsFrom(p.X, cell.Base.x), UnitsFrom(p.Y, cell.Base.y)) * cell.Scale;
    along = clamp(along, ResidentClampLow, ResidentClampHigh);
    float2 center = ResidentSwap != 0 ? along.yx : along;
    float reach = ResidentSize * 0.5 + 0.5;
    float2 low = floor(center - reach);
    float2 high = ceil(center + reach);
    float2 corner = float2((vertex & 2) != 0 ? high.x : low.x, (vertex & 1) != 0 ? high.y : low.y);

    // The predicate is judged at the center, so that a marker is faded whole, never cut (design §6.4 "生の点の強調").
    float share = Holds(ResidentHighlight, center) ? 1 : Faded;
    ResidentVertex output;
    output.Position = float4(corner.x * ResidentInverseSize.x * 2 - 1, 1 - corner.y * ResidentInverseSize.y * 2, share, 1);
    output.Center = center;
    return output;
}

// (sin θ_k, cos θ_k) of θ_k = σ · (Start + 2πk / L), k = 0 .. L − 1, computed by the CPU in double and rounded to float
// (design §5.5.2 "角度の写し方" "表", Issue #806 Decision 1).
StructuredBuffer<float2> PolarTable : register(t5);

// The direction (sin θ, cos θ) of an angle pixel a, given as its whole pixels ⌊a⌋ and its fraction a − ⌊a⌋: the table's
// entry at ⌊a⌋ wrapped into [0, L), turned by the fraction's angle δ = σ · (a − ⌊a⌋) · 2π / L with sin δ ≈ δ − δ³/6 and cos δ ≈ 1 − δ²/2 (design §5.5.2 "引き方"). |δ| is under 2π / L,
// so the error of the series is far under the float's. The shader's sincos is not used: WARP's was 2.4 to 7 times as far
// off as the hardware's (spike #514).
float2 PolarDirection(float whole, float fraction)
{
    int length = (int)PolarLength;

    // The turns by a float division (an integer modulus is slow), then the one step its rounding can miss.
    int k = (int)whole - (int)floor(whole * PolarInverseLength) * length;
    k = k < 0 ? k + length : k >= length ? k - length : k;
    float2 entry = PolarTable[k];
    float delta = PolarSigma * fraction * PolarTurn;
    float square = delta * delta;
    float sine = delta - delta * square * (1.0 / 6.0);
    float cosine = 1 - square * 0.5;
    return float2(entry.x * cosine + entry.y * sine, entry.y * cosine - entry.x * sine);
}

// Each cell's units of a turn on a polar panel's angle axis, U = L ÷ |scale|, as its whole part and its fraction (asuint);
// a whole part of 0 for a cell no point of which lies a turn from its base, or an axis that clamps (design §5.5.2 "基準の
// 画素", Issue #806 Decision 9).
StructuredBuffer<uint2> Turns : register(t6);

// The units from a cell's base to a point on a polar panel's angle axis, less the whole turns among them: d − m U with
// m = ⌊d ÷ U_whole⌋, taken in integers and the fraction before the float conversion, so that the float holds less than
// a turn of units and a point many turns from its base keeps the precision of one inside a turn. Signed as UnitsFrom.
float AngleUnitsFrom(uint position, uint base, uint2 turn)
{
    bool up = position >= base;
    uint units = up ? position - base : base - position;
    float rest = (float)units;
    if (turn.x != 0 && units >= turn.x)
    {
        uint whole = units / turn.x;
        rest = (float)(units - whole * turn.x) - (float)whole * asfloat(turn.y);
    }

    return up ? rest : -rest;
}

// The place of a resident marker of a polar panel in its cell (design §5.5.2 "索引の道の polar" "写し方", row R3e2), as
// ResidentMarkerVS places it, in the stretched space (along the data's x and y axes, held where an axis clamps): a the angle
// pixel and c the radius pixel. The functions below have no early return, which the compiler would turn into more code.
struct PolarPlace
{
    ResidentCell Cell;
    float2 Units;
    float2 AngleRadius;
};

// The angle's units from the base lose their whole turns first (AngleUnitsFrom), which move no point.
PolarPlace PolarPlaceOf(ResidentPoint p)
{
    PolarPlace place;
    place.Cell = Cells[ResidentCells + p.Cell];
    uint2 turn = Turns[PolarTurns + p.Cell];
    place.Units = PolarThetaIsY != 0
        ? float2(UnitsFrom(p.X, place.Cell.Base.x), AngleUnitsFrom(p.Y, place.Cell.Base.y, turn))
        : float2(AngleUnitsFrom(p.X, place.Cell.Base.x, turn), UnitsFrom(p.Y, place.Cell.Base.y));
    float2 along = place.Cell.Pixel + place.Units * place.Cell.Scale;
    along = clamp(along, ResidentClampLow, ResidentClampHigh);
    place.AngleRadius = PolarThetaIsY != 0 ? along.yx : along;
    return place;
}

// False for a point that is not drawn: with c below 0 past the width of the inner edge, or past R − r0 + OuterTolerance.
bool PolarHolds(PolarPlace place)
{
    // The inner edge c = 0 with the width the GPU cannot tell from it: a point's units are floored, so a value at the edge
    // comes up to a unit under it, and the float sum of c rounds by up to 2^-23 of its two parts. A point that far under 0
    // is drawn, as the CPU path draws a point at 0 (design §5.5.2 "範囲の端").
    float radiusBase = PolarThetaIsY != 0 ? place.Cell.Pixel.x : place.Cell.Pixel.y;
    float radiusScale = PolarThetaIsY != 0 ? place.Cell.Scale.x : place.Cell.Scale.y;
    float radiusStep = (PolarThetaIsY != 0 ? place.Units.x : place.Units.y) * radiusScale;
    float under = abs(radiusScale) + (abs(radiusBase) + abs(radiusStep)) * (1.0 / 8388608.0);
    return place.AngleRadius.y >= -under && place.AngleRadius.y <= PolarOuter;
}

// The pixel of a place, as PolarTransform.Map maps it: r = r0 + c, the center + r · (sin θ, −cos θ).
float2 PolarCenterOf(PolarPlace place)
{
    // The angle pixel as its whole pixels and its fraction, each of the base and of the step summed apart: their float sum
    // reaches 2L, where a float keeps half the bits it keeps under L. A clamped angle, inside [0, L], is split as it is.
    float base = PolarThetaIsY != 0 ? place.Cell.Pixel.y : place.Cell.Pixel.x;
    float step = PolarThetaIsY != 0 ? place.Units.y * place.Cell.Scale.y : place.Units.x * place.Cell.Scale.x;
    float baseWhole = floor(base);
    float stepWhole = floor(step);
    float whole = baseWhole + stepWhole;
    float fraction = (base - baseWhole) + (step - stepWhole);
    if (fraction >= 1)
    {
        whole += 1;
        fraction -= 1;
    }

    float least = PolarThetaIsY != 0 ? ResidentClampLow.y : ResidentClampLow.x;
    float most = PolarThetaIsY != 0 ? ResidentClampHigh.y : ResidentClampHigh.x;
    if (!(base + step >= least && base + step <= most))
    {
        whole = floor(place.AngleRadius.x);
        fraction = place.AngleRadius.x - whole;
    }

    float2 direction = PolarDirection(whole, fraction);
    return PolarCenter + (PolarInner + place.AngleRadius.y) * float2(direction.x, -direction.y);
}

// A resident marker of a polar panel. The four vertices of a point that is not drawn share one position outside the clip
// space, so its triangles have no area and are culled, and its center is NaN, which only marks it for a test that reads the
// centers through a stream output. A polar panel takes no selection, so the share is 1.
ResidentVertex PolarMarkerVS(uint vertex : SV_VertexID, uint instance : SV_InstanceID)
{
    PolarPlace place = PolarPlaceOf(Points[ResidentFirst + instance]);
    ResidentVertex output;
    if (!PolarHolds(place))
    {
        output.Position = float4(-2, -2, 1, 1);
        output.Center = asfloat(0x7FC00000).xx;
        return output;
    }

    float2 center = PolarCenterOf(place);
    float reach = ResidentSize * 0.5 + 0.5;
    float2 low = floor(center - reach);
    float2 high = ceil(center + reach);
    float2 corner = float2((vertex & 2) != 0 ? high.x : low.x, (vertex & 1) != 0 ? high.y : low.y);
    output.Position = float4(corner.x * ResidentInverseSize.x * 2 - 1, 1 - corner.y * ResidentInverseSize.y * 2, 1, 1);
    output.Center = center;
    return output;
}

// The share of a pixel the run's shape covers.
float ResidentCoverage(ResidentVertex input)
{
    return ShapeCoverage(
        ResidentKind & 0xFF,
        input.Position.xy,
        input.Center,
        ResidentSize * 0.5,
        (ResidentKind >> 8) * (0.5 / 16.0));
}

// A run with no highlight (ResidentHighlight 0), whose every share is 1: the depth is not read. With the read, 1e7 discs of
// 6 DIP over the whole view took 0.89 to 0.99 ms more GPU time (Issue #592; design §6.4 "強調のない run の描き方").
float4 ResidentMarkerPS(ResidentVertex input) : SV_Target
{
    return ResidentColor * ResidentCoverage(input);
}

// A run with a highlight: the color times the share the vertex shader judged at the center (row R3c).
float4 ResidentHighlightPS(ResidentVertex input) : SV_Target
{
    return ResidentColor * (ResidentCoverage(input) * input.Position.z);
}

// Resident markers with a color and a size of their own (design §5.1, §5.5.2 "行 R3d2 のエンコードの列", row R3d2): each
// point has 4 more bytes beside its page (PointCode in Core), the place of its color in the color table and its diameter. A
// run of them is drawn by entry points of its own, so that a run in one color and one size keeps its shaders as they are.

cbuffer ResidentCodes : register(b2)
{
    uint CodeFirst;               // the run's first code in the page of codes
    int CodeTable;                // the row of the color table, or -1 for points in the run's color
    uint CodeReverse;             // not 0 when the color scale is reversed
    float CodeOpacity;            // the layer's opacity, which a color of the table takes
    float CodeLeast;              // the least diameter, in physical pixels
    float CodeStep;               // the pixels from a size to the next one
    float2 CodeUnused;
};

StructuredBuffer<uint> Codes : register(t7);
Texture2D<float4> CodeColors : register(t8);

struct EncodedVertex
{
    float4 Position : SV_Position;
    nointerpolation float3 Center : CENTER;   // the center, and the radius
    nointerpolation float4 Color : COLOR;     // premultiplied
};

// The color of a code as ColorMap.Map finds it (PointCode.ColorOf), at the layer's opacity as the CPU path rounds its alpha.
float4 CodeColor(uint code)
{
    if (CodeTable < 0)
    {
        return ResidentColor;
    }

    uint index = code & 0xFF;
    index = CodeReverse != 0 ? 255 - index + ((code >> 8) & 1) : index;
    float4 color = CodeColors.Load(int3(index, CodeTable, 0));
    float alpha = round(color.a * 255 * CodeOpacity) / 255;
    return float4(color.rgb * alpha, alpha);
}

EncodedVertex Encoded(uint vertex, uint code, float2 center, float share)
{
    float diameter = CodeLeast + (float)((code >> 16) - 1) * CodeStep;
    float reach = diameter * 0.5 + 0.5;
    float2 low = floor(center - reach);
    float2 high = ceil(center + reach);
    float2 corner = float2((vertex & 2) != 0 ? high.x : low.x, (vertex & 1) != 0 ? high.y : low.y);
    EncodedVertex output;
    output.Position = float4(corner.x * ResidentInverseSize.x * 2 - 1, 1 - corner.y * ResidentInverseSize.y * 2, share, 1);
    output.Center = float3(center, diameter * 0.5);
    output.Color = CodeColor(code);
    return output;
}

// A point that is not drawn, as PolarMarkerVS leaves one out: a size of 0, for a value of the color or the size that is
// missing, or a point outside a polar panel's circle.
EncodedVertex NotDrawn()
{
    EncodedVertex output;
    output.Position = float4(-2, -2, 1, 1);
    output.Center = asfloat(0x7FC00000).xxx;
    output.Color = 0;
    return output;
}

EncodedVertex EncodedMarkerVS(uint vertex : SV_VertexID, uint instance : SV_InstanceID)
{
    uint code = Codes[CodeFirst + instance];
    if ((code >> 16) == 0)
    {
        return NotDrawn();
    }

    ResidentPoint p = Points[ResidentFirst + instance];
    ResidentCell cell = Cells[ResidentCells + p.Cell];
    float2 along = cell.Pixel + float2(UnitsFrom(p.X, cell.Base.x), UnitsFrom(p.Y, cell.Base.y)) * cell.Scale;
    along = clamp(along, ResidentClampLow, ResidentClampHigh);
    float2 center = ResidentSwap != 0 ? along.yx : along;
    return Encoded(vertex, code, center, Holds(ResidentHighlight, center) ? 1 : Faded);
}

EncodedVertex EncodedPolarMarkerVS(uint vertex : SV_VertexID, uint instance : SV_InstanceID)
{
    uint code = Codes[CodeFirst + instance];
    PolarPlace place = PolarPlaceOf(Points[ResidentFirst + instance]);
    if ((code >> 16) == 0 || !PolarHolds(place))
    {
        return NotDrawn();
    }

    return Encoded(vertex, code, PolarCenterOf(place), 1);
}

float EncodedCoverage(EncodedVertex input)
{
    return ShapeCoverage(ResidentKind & 0xFF, input.Position.xy, input.Center.xy, input.Center.z, (ResidentKind >> 8) * (0.5 / 16.0));
}

float4 EncodedMarkerPS(EncodedVertex input) : SV_Target
{
    return input.Color * EncodedCoverage(input);
}

float4 EncodedHighlightPS(EncodedVertex input) : SV_Target
{
    return input.Color * (EncodedCoverage(input) * input.Position.z);
}
