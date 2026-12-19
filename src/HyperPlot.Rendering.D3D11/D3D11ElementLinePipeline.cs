using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace HyperPlot.Rendering.D3D11;

/// <summary>
/// The GPU objects of the element lines (design §5.3 "線分ごとの色", row R3e4): the shaders, the blend and rasterizer states,
/// the constant buffer, and the dynamic structured buffer of element records. A call draws one layer's elements with one
/// <c>DrawInstanced</c>, a quad a part, over the target. Made with the device and made again after a loss.
/// </summary>
internal sealed unsafe class D3D11ElementLinePipeline
{
    private readonly D3D11Backend _backend;
    private ID3D11VertexShader* _vertexShader;
    private ID3D11PixelShader* _solidShader;
    private ID3D11PixelShader* _maskShader;
    private ID3D11PixelShader* _dashMaskShader;
    private ID3D11BlendState* _overBlend;
    private ID3D11RasterizerState* _rasterizer;
    private ID3D11Buffer* _constants;
    private ID3D11Buffer* _instances;
    private ID3D11ShaderResourceView* _instanceView;
    private int _instanceCapacity;

    internal D3D11ElementLinePipeline(D3D11Backend backend) => _backend = backend;

    /// <summary>Gets the capacity of the element buffer, for the tests of its growth.</summary>
    internal int InstanceCapacity => _instanceCapacity;

    internal void Make()
    {
        var device = _backend.Device;
        fixed (byte* code = Shaders.ElementVS)
        {
            ID3D11VertexShader* shader;
            _backend.Check(device->CreateVertexShader(code, (nuint)Shaders.ElementVS.Length, null, &shader), "CreateVertexShader");
            _vertexShader = shader;
        }

        _solidShader = MakePixelShader(Shaders.ElementPS);
        _maskShader = MakePixelShader(Shaders.ElementMaskPS);
        _dashMaskShader = MakePixelShader(Shaders.ElementDashMaskPS);

        // Each element over the target, premultiplied, in the order of the primitives (design §5.3 "重なる順").
        var blend = default(D3D11_BLEND_DESC);
        blend.RenderTarget[0] = new D3D11_RENDER_TARGET_BLEND_DESC
        {
            BlendEnable = BOOL.TRUE,
            SrcBlend = D3D11_BLEND.D3D11_BLEND_ONE,
            DestBlend = D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA,
            BlendOp = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
            SrcBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE,
            DestBlendAlpha = D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA,
            BlendOpAlpha = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
            RenderTargetWriteMask = (byte)D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_ALL,
        };
        ID3D11BlendState* blendState;
        _backend.Check(device->CreateBlendState(&blend, &blendState), "CreateBlendState");
        _overBlend = blendState;

        var rasterizer = new D3D11_RASTERIZER_DESC
        {
            FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID,
            CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE,
            DepthClipEnable = BOOL.TRUE,
            ScissorEnable = BOOL.TRUE,
        };
        ID3D11RasterizerState* state;
        _backend.Check(device->CreateRasterizerState(&rasterizer, &state), "CreateRasterizerState");
        _rasterizer = state;

        var constants = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)sizeof(ElementConstants),
            Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
        };
        ID3D11Buffer* buffer;
        _backend.Check(device->CreateBuffer(&constants, null, &buffer), "CreateBuffer");
        _constants = buffer;
        _instanceCapacity = 0;
    }

    internal void Release()
    {
        Release(ref _instanceView);
        Release(ref _instances);
        Release(ref _constants);
        Release(ref _rasterizer);
        Release(ref _overBlend);
        Release(ref _dashMaskShader);
        Release(ref _maskShader);
        Release(ref _solidShader);
        Release(ref _vertexShader);
        _instanceCapacity = 0;
    }

    /// <summary>Sends the list's element records, growing the buffer to twice its size when they do not fit.</summary>
    internal void Upload(ReadOnlySpan<ElementLineRecord> elements)
    {
        if (elements.IsEmpty)
        {
            return;
        }

        if (elements.Length > _instanceCapacity)
        {
            Grow(elements.Length);
        }

        // The mapped memory holds capacity records; the span bounds the copy to the records there are.
        D3D11_MAPPED_SUBRESOURCE mapped;
        _backend.Check(_backend.Context->Map((ID3D11Resource*)_instances, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped), "Map");
        elements.CopyTo(new Span<ElementLineRecord>(mapped.pData, _instanceCapacity));
        _backend.Context->Unmap((ID3D11Resource*)_instances, 0);
    }

    /// <summary>Sets what every call shares: after a step of another kind, which binds its own.</summary>
    internal void Bind(D3D11RenderTarget target)
    {
        var context = _backend.Context;
        var viewport = new D3D11_VIEWPORT
        {
            Width = target.Description.Width,
            Height = target.Description.Height,
            MaxDepth = 1,
        };
        context->RSSetViewports(1, &viewport);
        context->RSSetState(_rasterizer);
        context->IASetInputLayout(null);
        context->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
        var constants = _constants;
        context->VSSetConstantBuffers(0, 1, &constants);
        context->PSSetConstantBuffers(0, 1, &constants);
        var instanceView = _instanceView;
        context->VSSetShaderResources(0, 1, &instanceView);
        context->PSSetShaderResources(0, 1, &instanceView);
        context->VSSetShader(_vertexShader, null, 0);
        context->OMSetBlendState(_overBlend, null, 0xFFFFFFFF);
        var view = target.View;
        context->OMSetRenderTargets(1, &view, null);
    }

    /// <summary>Draws one call: its elements under its clip, a quad a part, in one <c>DrawInstanced</c>.</summary>
    internal void Draw(D3D11RenderTarget target, in ElementLineCall call)
    {
        var width = target.Description.Width;
        var height = target.Description.Height;
        var scissor = new RECT(
            (int)Math.Clamp(call.Clip.Left, 0, width),
            (int)Math.Clamp(call.Clip.Top, 0, height),
            (int)Math.Clamp(call.Clip.Right, 0, width),
            (int)Math.Clamp(call.Clip.Bottom, 0, height)
        );
        if (scissor.left >= scissor.right || scissor.top >= scissor.bottom)
        {
            return;
        }

        var context = _backend.Context;
        context->RSSetScissorRects(1, &scissor);
        var style = call.Style;
        var sampled = RenderList.SamplesElements(style);
        var dash = style.Dash.GetValueOrDefault();
        var ends = default(DashEnds);
        var sum = 0f;
        for (var i = 0; i < dash.Count; i++)
        {
            sum += dash[i];
            ends[i] = sum;
        }

        // A square cap reaches √2 half widths from its end's corner; the other shapes half a width (design §5.3).
        var half = style.Width * 0.5f;
        var values = new ElementConstants
        {
            InverseWidth = 1f / width,
            InverseHeight = 1f / height,
            First = (uint)call.Start,
            Parts = (uint)call.Parts,
            HalfWidth = half,
            Cap = (uint)style.Cap,
            DashOffset = dash.Offset,
            IntervalCount = (uint)dash.Count,
            CapAxisX = call.CapsAlongY ? 0 : 1,
            CapAxisY = call.CapsAlongY ? 1 : 0,
            Reach = (half * (sampled && style.Cap == LineCap.Square ? 1.4143f : 1)) + 1,
            Ends = ends,
        };
        D3D11_MAPPED_SUBRESOURCE mapped;
        _backend.Check(context->Map((ID3D11Resource*)_constants, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped), "Map");
        *(ElementConstants*)mapped.pData = values;
        context->Unmap((ID3D11Resource*)_constants, 0);

        // The shader is chosen once a call: the samples' loops are of their own (.cursor/rules/perf.mdc).
        var shader =
            !sampled ? _solidShader
            : dash.Count > 0 ? _dashMaskShader
            : _maskShader;
        context->PSSetShader(shader, null, 0);
        context->DrawInstanced(4, (uint)(call.Count * call.Parts), 0, 0);
    }

    /// <summary>Leaves nothing bound, so that a readback or a clear finds the target free.</summary>
    internal void Unbind()
    {
        var context = _backend.Context;
        ID3D11ShaderResourceView* noView = null;
        context->VSSetShaderResources(0, 1, &noView);
        context->PSSetShaderResources(0, 1, &noView);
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

    private ID3D11PixelShader* MakePixelShader(ReadOnlySpan<byte> bytecode)
    {
        fixed (byte* code = bytecode)
        {
            ID3D11PixelShader* shader;
            _backend.Check(_backend.Device->CreatePixelShader(code, (nuint)bytecode.Length, null, &shader), "CreatePixelShader");
            return shader;
        }
    }

    private void Grow(int needed)
    {
        Release(ref _instanceView);
        Release(ref _instances);
        var capacity = Math.Max(needed, Math.Max(256, _instanceCapacity * 2));
        var description = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)(capacity * sizeof(ElementLineRecord)),
            Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
            MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_BUFFER_STRUCTURED,
            StructureByteStride = (uint)sizeof(ElementLineRecord),
        };
        ID3D11Buffer* buffer;
        _backend.Check(_backend.Device->CreateBuffer(&description, null, &buffer), "CreateBuffer");
        _instances = buffer;
        var view = new D3D11_SHADER_RESOURCE_VIEW_DESC
        {
            Format = DXGI_FORMAT.DXGI_FORMAT_UNKNOWN,
            ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_BUFFER,
        };
        view.Buffer.FirstElement = 0;
        view.Buffer.NumElements = (uint)capacity;
        ID3D11ShaderResourceView* resourceView;
        _backend.Check(_backend.Device->CreateShaderResourceView((ID3D11Resource*)_instances, &view, &resourceView), "CreateShaderResourceView");
        _instanceView = resourceView;
        _instanceCapacity = capacity;
    }

    /// <summary>The ends of up to 8 dash intervals, summed from the pattern's start: the <c>Ends</c> of ElementLines.hlsl.</summary>
    [System.Runtime.CompilerServices.InlineArray(LineDash.MaxIntervals)]
    private struct DashEnds
    {
        private float _element;
    }

    /// <summary>The <c>ElementLines</c> constant buffer of ElementLines.hlsl, 80 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ElementConstants
    {
        public float InverseWidth;
        public float InverseHeight;
        public uint First;
        public uint Parts;
        public float HalfWidth;
        public uint Cap;
        public float DashOffset;
        public uint IntervalCount;
        public float CapAxisX;
        public float CapAxisY;
        public float Reach;
        public uint Unused;
        public DashEnds Ends;
    }
}
