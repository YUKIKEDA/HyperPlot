using System.Numerics;
using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace HyperPlot.Rendering.D3D11;

/// <summary>
/// The GPU objects of the markers in three dimensions (design §5.3 "深度", ADR 0004, row K1b): the shaders of Markers3D.hlsl,
/// the constant buffer, and the marker records. Made with the device and made again after a loss.
/// </summary>
internal sealed unsafe class D3D11Marker3DPipeline(D3D11Backend backend, D3D11DepthStates states)
{
    private readonly D3D11RecordBuffer<Marker3DRecord> _instances = new(backend);
    private ID3D11VertexShader* _vertexShader;
    private ID3D11PixelShader* _wholePs;
    private ID3D11PixelShader* _corePs;
    private ID3D11PixelShader* _edgePs;
    private ID3D11Buffer* _constants;

    /// <summary>Gets the capacity of the marker buffer, for the tests of its growth.</summary>
    internal int InstanceCapacity => _instances.Capacity;

    internal void Make()
    {
        _vertexShader = states.MakeVertexShader(Shaders.Marker3DVS);
        _wholePs = states.MakePixelShader(Shaders.MarkerPS);
        _corePs = states.MakePixelShader(Shaders.MarkerCore3DPS);
        _edgePs = states.MakePixelShader(Shaders.MarkerEdge3DPS);
        _constants = states.MakeConstants(sizeof(Constants));
    }

    internal void Release()
    {
        _instances.Release();
        D3D11DepthStates.Release(ref _constants);
        D3D11DepthStates.Release(ref _edgePs);
        D3D11DepthStates.Release(ref _corePs);
        D3D11DepthStates.Release(ref _wholePs);
        D3D11DepthStates.Release(ref _vertexShader);
    }

    /// <summary>Sends the list's marker records.</summary>
    internal void Upload(ReadOnlySpan<Marker3DRecord> markers) => _instances.Upload(markers);

    /// <summary>Sets what every call shares: after a step of another kind, which binds its own.</summary>
    internal void Bind(D3D11RenderTarget target)
    {
        states.BindQuads(target);
        var context = backend.Context;
        var constants = _constants;
        context->VSSetConstantBuffers(0, 1, &constants);
        var view = _instances.View;
        context->VSSetShaderResources(0, 1, &view);
        context->VSSetShader(_vertexShader, null, 0);
        context->OMSetBlendState(states.Over, null, 0xFFFFFFFF);
    }

    /// <summary>Draws one call: once, or its cores and then its edges when it writes depth.</summary>
    internal void Draw(D3D11RenderTarget target, in Marker3DCall call)
    {
        var context = backend.Context;
        var width = target.Description.Width;
        var height = target.Description.Height;
        var scissor = new RECT(
            (int)Math.Clamp(call.Clip.Left, 0, width),
            (int)Math.Clamp(call.Clip.Top, 0, height),
            (int)Math.Clamp(call.Clip.Right, 0, width),
            (int)Math.Clamp(call.Clip.Bottom, 0, height)
        );
        context->RSSetScissorRects(1, &scissor);
        D3D11_MAPPED_SUBRESOURCE mapped;
        backend.Check(context->Map((ID3D11Resource*)_constants, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped), "Map");
        *(Constants*)mapped.pData = new Constants
        {
            Transform = call.Transform,
            InverseWidth = 1f / width,
            InverseHeight = 1f / height,
            First = (uint)call.Start,
        };
        context->Unmap((ID3D11Resource*)_constants, 0);

        var view = target.View;
        var depth = call.Depth == DepthMode.None ? null : target.DepthView;
        context->OMSetRenderTargets(1, &view, depth);
        if (call.Depth != DepthMode.TestWrite)
        {
            context->OMSetDepthStencilState(call.Depth == DepthMode.None ? states.None : states.TestLess, 0);
            context->PSSetShader(_wholePs, null, 0);
            context->DrawInstanced(4, (uint)call.Count, 0, 0);
            return;
        }

        context->OMSetDepthStencilState(states.WriteLess, 0);
        context->PSSetShader(_corePs, null, 0);
        context->DrawInstanced(4, (uint)call.Count, 0, 0);
        context->OMSetDepthStencilState(states.TestLess, 0);
        context->PSSetShader(_edgePs, null, 0);
        context->DrawInstanced(4, (uint)call.Count, 0, 0);
    }

    /// <summary>Leaves nothing bound, and the depth state the two-dimensional commands draw with.</summary>
    internal void Unbind()
    {
        var context = backend.Context;
        ID3D11ShaderResourceView* noView = null;
        context->VSSetShaderResources(0, 1, &noView);
        context->OMSetRenderTargets(0, null, null);
        context->OMSetDepthStencilState(states.None, 0);
    }

    /// <summary>The <c>Markers3D</c> constant buffer of Markers3D.hlsl, 80 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Constants
    {
        public Matrix4x4 Transform;
        public float InverseWidth;
        public float InverseHeight;
        public uint First;
        public uint Unused;
    }
}
