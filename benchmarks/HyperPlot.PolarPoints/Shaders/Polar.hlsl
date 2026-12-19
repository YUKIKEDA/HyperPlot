// SPIKE (row R3e2, Issue #514): the vertex shaders that map a resident point of a polar panel to the target. Not product
// code. The product's Markers.hlsl is included as it is, so that the cartesian resident markers (ResidentMarkerVS), their
// pixel shader (ResidentMarkerPS), and the CPU path's markers (MarkerVS, MarkerPS) are the product's own.
//
// A polar point's position in its cell is placed as ResidentMarkerVS places it, in the stretched space: the angle pixel a
// and the radius pixel c (design §4.4, row G11). Each variant then maps (a, c) to the target as PolarTransform.Map does:
// θ = σ · (Start + a / L · 2π), r = r0 + c, the point center + r · (sin θ, −cos θ); a point with c below 0 or past
// R − r0 + 0.25 is not drawn. The variants differ in how they find sin θ and cos θ:
//   PolarSincosVS: sincos of θ in float32, as written.
//   PolarTurnsVS:  the angle in turns, reduced to [−1/2, 1/2) before sincos.
//   PolarTableVS:  a table of L entries of (sin, cos) at the whole angle pixels, computed by the CPU in double, read at
//                  ⌊a⌋ and ⌊a⌋ + 1 (one turn on), and interpolated linearly by the fraction of a.
//   PolarRotateVS: the same table read at ⌊a⌋ alone, turned by the fraction's angle δ with sin δ ≈ δ − δ³/6 and
//                  cos δ ≈ 1 − δ²/2 (δ is at most 2π / L, under 2e-3 for R ≥ 540).

#include "../../../src/HyperPlot.Rendering.D3D11/Shaders/Markers.hlsl"

cbuffer Polar : register(b2)
{
    float2 PolarCenter;       // the circle's center, physical pixels of the target
    float PolarInner;         // r0
    float PolarOuter;         // R − r0 + OuterTolerance: the largest radius pixel drawn
    float PolarSigma;         // 1 clockwise, −1 otherwise
    float PolarStart;         // Start, radians
    float PolarTurn;          // 2π / L, radians an angle pixel
    float PolarStartTurns;    // Start / 2π
    float PolarInverseLength; // 1 / L
    uint PolarLength;         // L
    uint PolarThetaIsY;       // not 0 when y is the angle
    uint PolarUnused;
};

// (sin θ_k, cos θ_k) of θ_k = σ · (Start + k / L · 2π), k = 0 .. L − 1, computed in double and rounded to float.
StructuredBuffer<float2> PolarTable : register(t5);

// The point's place in the stretched space, as ResidentMarkerVS finds it: along the data's x and y axes.
float2 PolarAlong(uint instance)
{
    ResidentPoint p = Points[ResidentFirst + instance];
    ResidentCell cell = Cells[ResidentCells + p.Cell];
    float2 along = cell.Pixel + float2(UnitsFrom(p.X, cell.Base.x), UnitsFrom(p.Y, cell.Base.y)) * cell.Scale;
    return clamp(along, ResidentClampLow, ResidentClampHigh);
}

// The table's entries at ⌊a⌋ and the one after, one turn on: the index wraps into [0, L).
void PolarEntries(float a, out float2 low, out float2 high, out float fraction)
{
    float whole = floor(a);
    fraction = a - whole;
    int length = (int)PolarLength;
    // The turns by a float division (an integer modulus is slow), then the one step its rounding can miss.
    int k = (int)whole - (int)floor(whole * PolarInverseLength) * length;
    k = k < 0 ? k + length : k >= length ? k - length : k;
    int next = k + 1 == length ? 0 : k + 1;
    low = PolarTable[k];
    high = PolarTable[next];
}

// The direction (sin θ, cos θ) of an angle pixel, by the variant.
float2 PolarSincos(float a)
{
    float s, c;
    sincos(PolarSigma * (PolarStart + a * PolarTurn), s, c);
    return float2(s, c);
}

float2 PolarTurns(float a)
{
    float turns = PolarStartTurns + a * PolarInverseLength;
    turns -= round(turns);
    float s, c;
    sincos(PolarSigma * (turns * 6.283185307179586), s, c);
    return float2(s, c);
}

float2 PolarTabled(float a)
{
    float2 low, high;
    float fraction;
    PolarEntries(a, low, high, fraction);
    return lerp(low, high, fraction);
}

float2 PolarRotated(float a)
{
    float2 low, high;
    float fraction;
    PolarEntries(a, low, high, fraction);
    float delta = PolarSigma * fraction * PolarTurn;
    float square = delta * delta;
    float sine = delta - delta * square * (1.0 / 6.0);
    float cosine = 1 - square * 0.5;
    return float2(low.x * cosine + low.y * sine, low.y * cosine - low.x * sine);
}

// The vertex of a mapped center, as ResidentMarkerVS makes it; a point outside the radii drawn makes four vertices outside
// the clip space, and its center NaN (which the stream output of the accuracy run reads).
ResidentVertex PolarVertex(uint vertex, float2 along, uint variant)
{
    float2 ac = PolarThetaIsY != 0 ? along.yx : along;
    ResidentVertex output;
    if (!(ac.y >= 0 && ac.y <= PolarOuter))
    {
        output.Position = float4(-2, -2, 0, 1);
        output.Center = asfloat(0x7FC00000).xx;
        return output;
    }

    float2 direction = variant == 0 ? PolarSincos(ac.x) : variant == 1 ? PolarTurns(ac.x) : variant == 2 ? PolarTabled(ac.x) : PolarRotated(ac.x);
    float r = PolarInner + ac.y;
    float2 center = PolarCenter + r * float2(direction.x, -direction.y);
    float reach = ResidentSize * 0.5 + 0.5;
    float2 low = floor(center - reach);
    float2 high = ceil(center + reach);
    float2 corner = float2((vertex & 2) != 0 ? high.x : low.x, (vertex & 1) != 0 ? high.y : low.y);
    output.Position = float4(corner.x * ResidentInverseSize.x * 2 - 1, 1 - corner.y * ResidentInverseSize.y * 2, 1, 1);
    output.Center = center;
    return output;
}

ResidentVertex PolarSincosVS(uint vertex : SV_VertexID, uint instance : SV_InstanceID)
{
    return PolarVertex(vertex, PolarAlong(instance), 0);
}

ResidentVertex PolarTurnsVS(uint vertex : SV_VertexID, uint instance : SV_InstanceID)
{
    return PolarVertex(vertex, PolarAlong(instance), 1);
}

ResidentVertex PolarTableVS(uint vertex : SV_VertexID, uint instance : SV_InstanceID)
{
    return PolarVertex(vertex, PolarAlong(instance), 2);
}

ResidentVertex PolarRotateVS(uint vertex : SV_VertexID, uint instance : SV_InstanceID)
{
    return PolarVertex(vertex, PolarAlong(instance), 3);
}
