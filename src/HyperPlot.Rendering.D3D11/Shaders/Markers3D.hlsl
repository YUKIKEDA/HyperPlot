// Point markers in three dimensions (design §5.3 "深度", §13.2 "行 K1", ADR 0004, row K1b). Marker3DVS projects each center with
// the call's matrix; the marker faces the screen, with the shape and the coverage of Markers.hlsl, at the depth of its center.
//   DepthMode.TestWrite: all markers of the call twice. First the pixels a marker covers by half or more (MarkerCore3DPS)
//     blend and write depth, tested LESS; then the rest of its edge (MarkerEdge3DPS) blends, tested alone.
//   DepthMode.Test and None: once, with Markers.hlsl's MarkerPS.

#include "Markers.hlsl"

cbuffer Markers3D : register(b0)
{
    row_major float4x4 PixelTransform;   // from (position, 1) to (pixel x · w, pixel y · w, z, w)
    float2 TargetInverseSize;            // 1 / target size
    uint CallFirst;                      // the call's first record in Instances3D
    uint CallUnused;
};

struct Marker3D
{
    float3 Position;      // from the transform's start point
    float Size;           // as Marker's
    uint Kind;
    uint Color;           // premultiplied RGBA8, R in the low byte
};

StructuredBuffer<Marker3D> Instances3D : register(t0);

// PixelTransform3D.cs has both values and says why.
static const float MaxDepth = asfloat(0x3F7FFFFF);
static const float FaceTolerance = 1.0 / 1048576.0;

MarkerVertex Marker3DVS(uint vertex : SV_VertexID, uint instance : SV_InstanceID)
{
    Marker3D marker = Instances3D[CallFirst + instance];
    float4 position = float4(marker.Position, 1);

    // precise: every pass must find the same bits for the same marker.
    precise float4 projected = mul(PixelTransform, position);
    float4 reach = mul(abs(PixelTransform), abs(position));
    MarkerVertex output;
    bool inside = projected.w > 0
        && projected.z >= -reach.z * FaceTolerance
        && projected.w - projected.z >= -(reach.z + reach.w) * FaceTolerance;
    precise float2 center = projected.xy / projected.w;
    precise float depth = clamp(projected.z / projected.w, 0, MaxDepth);
    float radius = marker.Size * 0.5;
    float2 low = floor(center - radius - 0.5);
    float2 high = ceil(center + radius + 0.5);
    float2 corner = float2((vertex & 2) != 0 ? high.x : low.x, (vertex & 1) != 0 ? high.y : low.y);

    // A marker outside the faces gets one corner four times: a quad of no area draws nothing.
    output.Position = inside
        ? float4(corner.x * TargetInverseSize.x * 2 - 1, 1 - corner.y * TargetInverseSize.y * 2, depth, 1)
        : float4(-2, -2, 0, 1);
    output.Center = center;
    output.Extent = float2(radius, (marker.Kind >> 8) * (0.5 / 16.0));
    output.Shape = marker.Kind & 0xFF;
    output.Color = float4(marker.Color & 0xFF, (marker.Color >> 8) & 0xFF, (marker.Color >> 16) & 0xFF, marker.Color >> 24) / 255.0;
    return output;
}

float4 MarkerCore3DPS(MarkerVertex input) : SV_Target
{
    float coverage = ShapeCoverage(input.Shape, input.Position.xy, input.Center, input.Extent.x, input.Extent.y);
    if (coverage < 0.5)
    {
        discard;
    }

    return input.Color * coverage;
}

float4 MarkerEdge3DPS(MarkerVertex input) : SV_Target
{
    float coverage = ShapeCoverage(input.Shape, input.Position.xy, input.Center, input.Extent.x, input.Extent.y);
    if (coverage <= 0 || coverage >= 0.5)
    {
        discard;
    }

    return input.Color * coverage;
}
