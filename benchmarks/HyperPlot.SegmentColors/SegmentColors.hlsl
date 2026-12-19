// SPIKE (row R3e4, Issue #516): elements of their own colors in one instanced draw, over the target in record order.
// One quad a part (a rule or segment has 1, an errorbar 3: its line, the low cap, the high cap). The pixel shader finds the
// element's part nearest the pixel (ties to the first); only that part's quad draws the pixel, with the coverage of the
// element's union (the R2 formula at the nearest distance). So each element reaches each pixel once, and the output
// merger blends the elements in primitive order: the same image as drawing each element alone, in order.

cbuffer Layer : register(b0)
{
    float2 InverseSize;
    float HalfWidth;
    uint Parts;           // 1 or 3
};

struct Element
{
    float2 A;
    float2 B;
    float Cap;            // the caps' half width (errorbar), along x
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

void PartOf(Element e, uint k, out float2 s, out float2 t)
{
    float2 across = float2(e.Cap, 0);
    s = k == 0 ? e.A : (k == 1 ? e.A : e.B) - across;
    t = k == 0 ? e.B : (k == 1 ? e.A : e.B) + across;
}

PartVertex PartVS(uint vertex : SV_VertexID, uint instance : SV_InstanceID)
{
    uint element = instance / Parts;
    uint part = instance - element * Parts;
    float2 s, t;
    PartOf(Elements[element], part, s, t);
    float2 direction = t - s;
    float length = sqrt(dot(direction, direction));
    float2 tangent = length > 1e-6 ? direction / length : float2(1, 0);
    float2 normal = float2(-tangent.y, tangent.x);
    float reach = HalfWidth + 1;
    float side = (vertex & 1) != 0 ? 1 : -1;
    float2 corner = (vertex & 2) != 0 ? t + tangent * reach : s - tangent * reach;
    PartVertex output;
    output.Position = ToClip(corner + normal * side * reach);
    output.Element = element;
    output.Part = part;
    return output;
}

float Distance(float2 p, float2 s, float2 t)
{
    float2 direction = t - s;
    float length = sqrt(dot(direction, direction));
    float2 tangent = length > 1e-6 ? direction / length : float2(1, 0);
    float along = clamp(dot(p - s, tangent), 0, length);
    return distance(p, s + tangent * along);
}

float4 PartPS(PartVertex input) : SV_Target
{
    Element e = Elements[input.Element];
    float2 p = input.Position.xy;
    float nearest = 1e9;
    uint owner = 0;
    [unroll]
    for (uint k = 0; k < 3; k++)
    {
        if (k < Parts)
        {
            float2 s, t;
            PartOf(e, k, s, t);
            float d = Distance(p, s, t);
            if (d < nearest)
            {
                nearest = d;
                owner = k;
            }
        }
    }

    float coverage = saturate(0.5 + HalfWidth - nearest) - saturate(0.5 - HalfWidth - nearest);
    if (owner != input.Part || coverage <= 0)
    {
        discard;
    }

    uint c = e.Color;
    float4 color = float4(c & 0xFF, (c >> 8) & 0xFF, (c >> 16) & 0xFF, c >> 24) / 255;
    return color * coverage;
}
