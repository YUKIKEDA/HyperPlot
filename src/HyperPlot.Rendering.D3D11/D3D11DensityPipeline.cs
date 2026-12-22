using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace HyperPlot.Rendering.D3D11;

/// <summary>
/// The GPU objects that composite the densities of a layer's parts whatever their order (design §5.3 "カテゴリの密度の合成",
/// row R3d1): the parts' tiles add to the target's sums (<see cref="D3D11RenderTarget.SumsView"/>), read as
/// the image pipeline reads them; then a resolve finds the largest sum of the panel, draws the panel, and writes 0 back.
/// </summary>
internal sealed unsafe class D3D11DensityPipeline
{
    // The side of the thread group in DensityLargest.hlsl.
    private const int GroupSide = 8;

    private readonly D3D11Backend _backend;
    private readonly D3D11ImagePipeline _images;
    private ID3D11PixelShader* _addShader;
    private ID3D11VertexShader* _panelShader;
    private ID3D11PixelShader* _resolveShader;
    private ID3D11PixelShader* _zeroShader;
    private ID3D11ComputeShader* _largestShader;
    private ID3D11BlendState* _addBlend;
    private ID3D11BlendState* _writeBlend;
    private ID3D11Buffer* _constants;
    private ID3D11Buffer* _largest;
    private ID3D11UnorderedAccessView* _largestAccess;
    private ID3D11ShaderResourceView* _largestView;

    internal D3D11DensityPipeline(D3D11Backend backend, D3D11ImagePipeline images) => (_backend, _images) = (backend, images);

    internal void Make()
    {
        var device = _backend.Device;
        fixed (byte* code = Shaders.DensityPanelVS)
        {
            ID3D11VertexShader* shader;
            _backend.Check(device->CreateVertexShader(code, (nuint)Shaders.DensityPanelVS.Length, null, &shader), "CreateVertexShader");
            _panelShader = shader;
        }

        fixed (byte* code = Shaders.DensityLargestCS)
        {
            ID3D11ComputeShader* shader;
            _backend.Check(device->CreateComputeShader(code, (nuint)Shaders.DensityLargestCS.Length, null, &shader), "CreateComputeShader");
            _largestShader = shader;
        }

        _addShader = MakePixelShader(Shaders.DensityAddPS);
        _resolveShader = MakePixelShader(Shaders.DensityResolvePS);
        _zeroShader = MakePixelShader(Shaders.DensityZeroPS);
        _addBlend = MakeBlend(add: true);
        _writeBlend = MakeBlend(add: false);

        var constants = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)sizeof(ResolveConstants),
            Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
        };
        ID3D11Buffer* buffer;
        _backend.Check(device->CreateBuffer(&constants, null, &buffer), "CreateBuffer");
        _constants = buffer;

        // The largest sum: one uint the compute shader writes and the resolve reads.
        var largest = new D3D11_BUFFER_DESC
        {
            ByteWidth = sizeof(uint),
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_UNORDERED_ACCESS | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE),
            MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_BUFFER_STRUCTURED,
            StructureByteStride = sizeof(uint),
        };
        _backend.Check(device->CreateBuffer(&largest, null, &buffer), "CreateBuffer");
        _largest = buffer;
        ID3D11UnorderedAccessView* access;
        _backend.Check(device->CreateUnorderedAccessView((ID3D11Resource*)_largest, null, &access), "CreateUnorderedAccessView");
        _largestAccess = access;
        ID3D11ShaderResourceView* view;
        _backend.Check(device->CreateShaderResourceView((ID3D11Resource*)_largest, null, &view), "CreateShaderResourceView");
        _largestView = view;
    }

    internal void Release()
    {
        Release(ref _largestView);
        Release(ref _largestAccess);
        Release(ref _largest);
        Release(ref _constants);
        Release(ref _writeBlend);
        Release(ref _addBlend);
        Release(ref _zeroShader);
        Release(ref _resolveShader);
        Release(ref _addShader);
        Release(ref _largestShader);
        Release(ref _panelShader);
    }

    /// <summary>Sets what the additions share: the image pipeline's records and pages, onto the target's sums.</summary>
    internal void BindAdds(D3D11RenderTarget target)
    {
        _images.Bind(target);
        var context = _backend.Context;
        context->PSSetShader(_addShader, null, 0);
        context->OMSetBlendState(_addBlend, null, 0xFFFFFFFF);
        var sums = target.SumsView;
        context->OMSetRenderTargets(1, &sums, null);
    }

    /// <summary>Sets what every resolve shares.</summary>
    internal void BindResolve(D3D11RenderTarget target)
    {
        _images.Bind(target);
        var context = _backend.Context;
        context->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        context->VSSetShader(_panelShader, null, 0);
        context->OMSetRenderTargets(0, null, null);
        var constants = _constants;
        context->PSSetConstantBuffers(1, 1, &constants);
    }

    /// <summary>
    /// Draws the sums of a panel on the target and writes 0 back (design §5.3), so that the next layer or panel adds from 0:
    /// the largest sum, the colors, and the zeros, each over the resolve's clip.
    /// </summary>
    internal void Resolve(D3D11RenderTarget target, in DensityResolve resolve)
    {
        var width = target.Description.Width;
        var height = target.Description.Height;
        var scissor = new RECT(
            (int)Math.Clamp(resolve.Clip.Left, 0, width),
            (int)Math.Clamp(resolve.Clip.Top, 0, height),
            (int)Math.Clamp(resolve.Clip.Right, 0, width),
            (int)Math.Clamp(resolve.Clip.Bottom, 0, height)
        );
        if (scissor.right <= scissor.left || scissor.bottom <= scissor.top)
        {
            return;
        }

        var context = _backend.Context;
        context->RSSetScissorRects(1, &scissor);
        var values = new ResolveConstants
        {
            Left = (uint)scissor.left,
            Top = (uint)scissor.top,
            Width = (uint)(scissor.right - scissor.left),
            Height = (uint)(scissor.bottom - scissor.top),
            Norm = (uint)resolve.Norm,
            Highlight = (uint)resolve.Highlight,
            Table = resolve.Table,
            Opacity = resolve.Opacity,
            ScaleTop = resolve.Top,
        };
        D3D11_MAPPED_SUBRESOURCE mapped;
        _backend.Check(context->Map((ID3D11Resource*)_constants, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped), "Map");
        *(ResolveConstants*)mapped.pData = values;
        context->Unmap((ID3D11Resource*)_constants, 0);

        ID3D11ShaderResourceView* noView = null;
        var sums = target.SumsResourceView;
        if (!(resolve.Top > 0))
        {
            var zeros = stackalloc uint[4];
            context->ClearUnorderedAccessViewUint(_largestAccess, zeros);
            context->CSSetShader(_largestShader, null, 0);
            var constants = _constants;
            context->CSSetConstantBuffers(1, 1, &constants);
            context->CSSetShaderResources(6, 1, &sums);
            var access = _largestAccess;
            context->CSSetUnorderedAccessViews(0, 1, &access, null);
            context->Dispatch((values.Width + GroupSide - 1) / GroupSide, (values.Height + GroupSide - 1) / GroupSide, 1);
            ID3D11UnorderedAccessView* noAccess = null;
            context->CSSetUnorderedAccessViews(0, 1, &noAccess, null);
            context->CSSetShaderResources(6, 1, &noView);
            context->CSSetShader(null, null, 0);
        }

        _images.SetOverBlend();
        var view = target.View;
        context->OMSetRenderTargets(1, &view, null);
        var largest = _largestView;
        context->PSSetShaderResources(6, 1, &sums);
        context->PSSetShaderResources(7, 1, &largest);
        context->PSSetShader(_resolveShader, null, 0);
        context->Draw(3, 0);

        // The sums cannot be read while they are the target.
        context->PSSetShaderResources(6, 1, &noView);
        context->PSSetShaderResources(7, 1, &noView);
        context->OMSetBlendState(_writeBlend, null, 0xFFFFFFFF);
        var sumsTarget = target.SumsView;
        context->OMSetRenderTargets(1, &sumsTarget, null);
        context->PSSetShader(_zeroShader, null, 0);
        context->Draw(3, 0);
        context->OMSetRenderTargets(0, null, null);
    }

    private static void Release<T>(ref T* pointer)
        where T : unmanaged
    {
        if (pointer != null)
        {
            _ = ((IUnknown*)pointer)->Release();
            pointer = null;
        }
    }

    private ID3D11PixelShader* MakePixelShader(ReadOnlySpan<byte> bytes)
    {
        fixed (byte* code = bytes)
        {
            ID3D11PixelShader* shader;
            _backend.Check(_backend.Device->CreatePixelShader(code, (nuint)bytes.Length, null, &shader), "CreatePixelShader");
            return shader;
        }
    }

    private ID3D11BlendState* MakeBlend(bool add)
    {
        var blend = default(D3D11_BLEND_DESC);
        blend.RenderTarget[0] = new D3D11_RENDER_TARGET_BLEND_DESC
        {
            BlendEnable = add ? BOOL.TRUE : BOOL.FALSE,
            SrcBlend = D3D11_BLEND.D3D11_BLEND_ONE,
            DestBlend = add ? D3D11_BLEND.D3D11_BLEND_ONE : D3D11_BLEND.D3D11_BLEND_ZERO,
            BlendOp = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
            SrcBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE,
            DestBlendAlpha = add ? D3D11_BLEND.D3D11_BLEND_ONE : D3D11_BLEND.D3D11_BLEND_ZERO,
            BlendOpAlpha = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
            RenderTargetWriteMask = (byte)D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_ALL,
        };
        ID3D11BlendState* state;
        _backend.Check(_backend.Device->CreateBlendState(&blend, &state), "CreateBlendState");
        return state;
    }

    /// <summary>The <c>Resolve</c> constant buffer of Image.hlsl, 48 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ResolveConstants
    {
        public uint Left;
        public uint Top;
        public uint Width;
        public uint Height;
        public uint Norm;
        public uint Highlight;
        public int Table;
        public float Opacity;
        public float ScaleTop;
        public float Unused0;
        public float Unused1;
        public float Unused2;
    }
}
