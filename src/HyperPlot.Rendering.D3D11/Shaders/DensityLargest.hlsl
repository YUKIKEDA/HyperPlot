// The largest density sum of a panel (design §5.5.2 "行 R3d1 のカテゴリの密度の合成", row R3d1): the top of the scale the
// resolve in Image.hlsl draws the panel under. Apart from that file, since a pixel shader's file declares no groupshared.

// As Image.hlsl has it.
cbuffer Resolve : register(b1)
{
    uint2 ResolveOrigin;
    uint2 ResolveSize;
};

Texture2D<float4> Sums : register(t6);
RWStructuredBuffer<uint> LargestSumOut : register(u0);

// The largest sum of the panel, as the bits of a float: those of floats of 0 or more order as their values do.
groupshared uint GroupLargest;

[numthreads(8, 8, 1)]
void DensityLargestCS(uint3 id : SV_DispatchThreadID, uint index : SV_GroupIndex)
{
    if (index == 0)
    {
        GroupLargest = 0;
    }

    GroupMemoryBarrierWithGroupSync();
    if (all(id.xy < ResolveSize))
    {
        InterlockedMax(GroupLargest, asuint(Sums.Load(int3(ResolveOrigin + id.xy, 0)).a));
    }

    GroupMemoryBarrierWithGroupSync();
    if (index == 0)
    {
        InterlockedMax(LargestSumOut[0], GroupLargest);
    }
}
