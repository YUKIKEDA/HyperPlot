// Image tiles (design §5.3, row G9). One quad a tile: its corners are the record's origin plus the drawn texel range along the
// tile's column and row vectors, a parallelogram that flip and a turned-over extent set. The pixel shader reads the tile's
// face of 258 x 258 (the tile and a border of a texel from its neighbors) with Load, nearest or bilinear, and paints a number
// through the scale's transform and the color table as ColorMap.Map does, or takes a premultiplied color as it is. A density
// tile (row R3b1) is a face of numbers read nearest, whose value 0 the flag of bit 6 leaves transparent.

cbuffer Images : register(b0)
{
    float2 InverseSize;
    uint First;
    uint Unused;
};

struct Image
{
    float2 Origin;
    float2 AlongU;
    float2 AlongV;
    float4 Range;        // u0, v0, u1, v1 in the tile's texels
    float2 SampleOrigin; // the face texel (border left out) that tile texel (0, 0) reads
    float SampleScale;
    uint Slice;
    uint Flags;          // bit 0 bilinear, bit 1 RGBA, bits 2-3 transform, bit 4 diverging, bit 5 reversed, bit 6 0 transparent
    uint Table;
    float Constant;
    float Low;
    float High;
    float Middle;
    float Opacity;
    uint Highlight;      // the number of the region whose outside the tile fades: its index in Highlights plus 1; 0 for none
    float2 Padding;
};

StructuredBuffer<Image> Instances : register(t0);
Texture2DArray<float> Values : register(t1);
Texture2DArray<float4> Colors : register(t2);
Texture2D<float4> Tables : register(t3);

// The regions of the selections the frame's highlights keep (design §6.4 "密度の強調", row R3c): as HighlightRegion in Core,
// and as Markers.hlsl has them, whose Holds this one repeats (a file is compiled alone).
struct HighlightRegion
{
    float4 Box;
    int2 MaskOrigin;
    uint MaskFirst;
    uint MaskStride;          // 0 for a region of no mask
};

StructuredBuffer<HighlightRegion> Highlights : register(t4);
StructuredBuffer<uint> HighlightMasks : register(t5);

// The share of its opacity a pixel outside the region keeps (Issue #471 Decision 12).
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

struct ImageVertex
{
    float4 Position : SV_Position;
    noperspective float2 Texel : TEXEL;
    nointerpolation uint Instance : INSTANCE;
};

ImageVertex ImageVS(uint vertex : SV_VertexID, uint instance : SV_InstanceID)
{
    Image image = Instances[First + instance];
    float u = (vertex & 2) != 0 ? image.Range.z : image.Range.x;
    float v = (vertex & 1) != 0 ? image.Range.w : image.Range.y;
    float2 corner = image.Origin + (u * image.AlongU) + (v * image.AlongV);
    ImageVertex output;
    output.Position = float4(corner.x * InverseSize.x * 2 - 1, 1 - corner.y * InverseSize.y * 2, 0, 1);
    output.Texel = float2(u, v);
    output.Instance = First + instance;
    return output;
}

// The scale's transform (design §4.2): linear, log10, symlog with its constant, pow with its exponent.
float Forward(float value, uint kind, float constant)
{
    if (kind == 1)
    {
        return log10(value);
    }

    if (kind == 2)
    {
        return sign(value) * log10(1 + abs(value) / constant);
    }

    if (kind == 3)
    {
        return sign(value) * pow(abs(value), constant);
    }

    return value;
}

// Whether a number is NaN, by its bits: the compiler takes value == value as always true.
bool IsMissing(float value)
{
    return (asuint(value) & 0x7FFFFFFF) > 0x7F800000;
}

// A number painted as ColorScale.Of and ColorMap.Map do: NaN and a value that does not map are transparent; t below 0 takes
// the first color, and the index is floor(t * 256), 255 at most. With bit 6, a value of exactly 0 is transparent too: an
// empty bin of a density tile. Read bilinear, that is a value whose four texels are all 0.
float4 Paint(Image image, float value)
{
    if (IsMissing(value) || ((image.Flags & 64) != 0 && value == 0))
    {
        return 0;
    }

    float s = Forward(value, (image.Flags >> 2) & 3, image.Constant);
    if (!isfinite(s))
    {
        return 0;
    }

    float t = (image.Flags & 16) != 0
        ? (s <= image.Middle ? 0.5 * (s - image.Low) / (image.Middle - image.Low) : 0.5 + 0.5 * (s - image.Middle) / (image.High - image.Middle))
        : (s - image.Low) / (image.High - image.Low);
    if ((image.Flags & 32) != 0)
    {
        t = 1 - t;
    }

    if (IsMissing(t))
    {
        return 0;
    }

    int index = t < 0 ? 0 : (t >= 1 ? 255 : (int)min(floor(t * 256), 255));
    float4 color = Tables.Load(int3(index, image.Table, 0));
    return float4(color.rgb * color.a, color.a);
}

// A face texel by its texel of the tile, the border included: -1 and 256 read the border.
int4 Face(int2 texel, uint slice)
{
    return int4(clamp(texel, -1, 256) + 1, slice, 0);
}

float4 ImagePS(ImageVertex input) : SV_Target
{
    Image image = Instances[input.Instance];
    float2 at = image.SampleOrigin + input.Texel * image.SampleScale;
    bool rgba = (image.Flags & 2) != 0;
    float4 color;
    if ((image.Flags & 1) == 0)
    {
        int4 texel = Face(int2(floor(at)), image.Slice);
        color = rgba ? Colors.Load(texel) : Paint(image, Values.Load(texel));
    }
    else
    {
        float2 corner = at - 0.5;
        float2 low = floor(corner);
        float2 weight = corner - low;
        int2 i = int2(low);
        int4 t00 = Face(i, image.Slice);
        int4 t10 = Face(i + int2(1, 0), image.Slice);
        int4 t01 = Face(i + int2(0, 1), image.Slice);
        int4 t11 = Face(i + int2(1, 1), image.Slice);
        float4 w = float4((1 - weight.x) * (1 - weight.y), weight.x * (1 - weight.y), (1 - weight.x) * weight.y, weight.x * weight.y);
        if (rgba)
        {
            color = Colors.Load(t00) * w.x + Colors.Load(t10) * w.y + Colors.Load(t01) * w.z + Colors.Load(t11) * w.w;
        }
        else
        {
            // The values are interpolated before they are painted (matplotlib's "data" stage); a NaN leaves its weight out.
            float4 values = float4(Values.Load(t00), Values.Load(t10), Values.Load(t01), Values.Load(t11));
            float4 present = float4(!IsMissing(values.x), !IsMissing(values.y), !IsMissing(values.z), !IsMissing(values.w));
            float total = dot(w, present);
            float4 kept = present > 0 ? values : 0;
            color = total > 0 ? Paint(image, dot(w, kept) / total) : 0;
        }
    }

    // A density's highlight cuts the tile by the region at each pixel's center (design §6.4 "密度の強調").
    return color * (image.Opacity * (Holds(image.Highlight, input.Position.xy) ? 1 : Faded));
}

// The densities of a layer's parts, composited whatever their order (design §5.3, §5.5.2 "行 R3d1 のカテゴリの密度の合成", row
// R3d1). The parts add their counts, normalized to points a square pixel, times their colors to a target of float32; one
// pass finds the largest sum in the panel (DensityLargest.hlsl); one draws the panel: the mean of the colors by the counts, at the opacity of
// the sum's place under the largest; and one writes 0 back.

cbuffer Resolve : register(b1)
{
    uint2 ResolveOrigin;    // the panel's part in the target, in whole pixels
    uint2 ResolveSize;
    uint ResolveNorm;       // DensityNorm: 0 Log, 1 Linear, 2 Cbrt
    uint ResolveHighlight;  // as Image.Highlight
    int ResolveTable;       // the row of the color table the place is read in, or -1 for the mean color
    float ResolveOpacity;
};

Texture2D<float4> Sums : register(t6);
StructuredBuffer<uint> LargestSum : register(t7);  // the bits of the float DensityLargest.hlsl wrote

// A tile's bin or a fill's one count: Low, High, and Middle are the part's color, and Opacity the points a square pixel of a
// count (ImageInstance.OfDensity).
float4 DensityAddPS(ImageVertex input) : SV_Target
{
    Image image = Instances[input.Instance];
    float count = 1;
    if ((image.Flags & 256) == 0)
    {
        count = Values.Load(Face(int2(floor(image.SampleOrigin + input.Texel * image.SampleScale)), image.Slice));
    }

    return float4(image.Low, image.High, image.Middle, 1) * (count * image.Opacity);
}

// One triangle over the whole target, which the scissor cuts to the panel.
float4 DensityPanelVS(uint vertex : SV_VertexID) : SV_Position
{
    return float4((vertex & 1) != 0 ? 3 : -1, (vertex & 2) != 0 ? -3 : 1, 0, 1);
}

// The norm of a sum before the top divides it. log(1 + v) of a small v is its series: 1 + v rounds v's digits away.
float Normed(float value)
{
    if (ResolveNorm == 1)
    {
        return value;
    }

    if (ResolveNorm == 2)
    {
        return pow(abs(value), 1.0 / 3);
    }

    return value < 0.01 ? value * (1 - value * (0.5 - value * (1.0 / 3 - value * 0.25))) : log(1 + value);
}

float4 DensityResolvePS(float4 position : SV_Position) : SV_Target
{
    float4 sum = Sums.Load(int3(position.xy, 0));
    if (!(sum.a > 0))
    {
        return 0;
    }

    float t = saturate(Normed(sum.a) / Normed(asfloat(LargestSum[0])));
    float4 color;
    if (ResolveTable < 0)
    {
        color = float4(saturate(sum.rgb / sum.a) * t, t);
    }
    else
    {
        color = Tables.Load(int3((int)min(floor(t * 256), 255), ResolveTable, 0));
        color = float4(color.rgb * color.a, color.a);
    }

    return color * (ResolveOpacity * (Holds(ResolveHighlight, position.xy) ? 1 : Faded));
}

float4 DensityZeroPS() : SV_Target
{
    return 0;
}

// The density of a layer whose points take their colors from numbers (design §5.5.2 "数の色の層の密度", row R3d2). A texel
// holds both what a bin is drawn by, in the 4 bytes of an RGBA texel: the count's float32 with its low 8 bits replaced by the
// place of the mean's color in the color table, and its sign by the bit that a reversed scale adds (PointCode in Core).

float4 MeanTexel(Image image, float2 texel, out float count)
{
    uint4 parts = (uint4)round(Colors.Load(Face(int2(floor(image.SampleOrigin + texel * image.SampleScale)), image.Slice)) * 255);
    count = asfloat((parts.y << 8) | (parts.z << 16) | ((parts.w & 0x7F) << 24));
    uint index = (image.Flags & 32) != 0 ? 255 - parts.x + (parts.w >> 7) : parts.x;
    return Tables.Load(int3(index, image.Table, 0));
}

// The mean's color, at the opacity of the count's place under the top: that of a layer in one color, whose ramp of 256
// colors goes from transparent to its own (DensityMath.Ramp).
float4 MeanPS(ImageVertex input) : SV_Target
{
    Image image = Instances[input.Instance];
    float count;
    float4 color = MeanTexel(image, input.Texel, count);
    if (!(count > 0))
    {
        return 0;
    }

    float t = Forward(count, (image.Flags >> 2) & 3, image.Constant) / image.High;
    float alpha = color.a * (t >= 0 ? min(floor(t * 256), 255) / 255 : 0);
    return float4(color.rgb, 1) * (alpha * image.Opacity * (Holds(image.Highlight, input.Position.xy) ? 1 : Faded));
}

// An addition to the density sums (DensityAddPS) whose every bin has a color of its own.
float4 MeanAddPS(ImageVertex input) : SV_Target
{
    Image image = Instances[input.Instance];
    float count;
    float4 color = MeanTexel(image, input.Texel, count);
    return float4(color.rgb, 1) * (count * image.Opacity);
}
