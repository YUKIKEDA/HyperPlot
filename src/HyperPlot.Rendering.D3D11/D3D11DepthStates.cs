using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace HyperPlot.Rendering.D3D11;

/// <summary>
/// The states and the makers the pipelines of three-dimensional marks share (design §5.3 "深度", row K1b): what each pass does with the depth
/// texture, the blends, and the rasterizer. Made with the device and made again after a loss.
/// </summary>
internal sealed unsafe class D3D11DepthStates(D3D11Backend backend)
{
    private ID3D11DepthStencilState* _none;
    private ID3D11DepthStencilState* _testLess;
    private ID3D11DepthStencilState* _writeLess;
    private ID3D11DepthStencilState* _testLessEqual;
    private ID3D11DepthStencilState* _writeLessEqual;
    private ID3D11BlendState* _over;
    private ID3D11RasterizerState* _rasterizer;

    /// <summary>Gets the state that neither tests nor writes, which every two-dimensional command draws with: D3D11's default state tests.</summary>
    internal ID3D11DepthStencilState* None => _none;

    /// <summary>Gets the state of the markers that test: nearer than what is there.</summary>
    internal ID3D11DepthStencilState* TestLess => _testLess;

    /// <summary>Gets the state of the markers' first pass, which writes too.</summary>
    internal ID3D11DepthStencilState* WriteLess => _writeLess;

    /// <summary>Gets the state of the lines' coverage pass: at least as near as what is there.</summary>
    internal ID3D11DepthStencilState* TestLessEqual => _testLessEqual;

    /// <summary>Gets the state of the lines' depth pass.</summary>
    internal ID3D11DepthStencilState* WriteLessEqual => _writeLessEqual;

    /// <summary>Gets the blend of a premultiplied color over the target.</summary>
    internal ID3D11BlendState* Over => _over;

    /// <summary>Gets the rasterizer state of every pass: no culling, with the scissor.</summary>
    internal ID3D11RasterizerState* Rasterizer => _rasterizer;

    internal void Make()
    {
        _none = MakeDepth(enable: false, write: false, D3D11_COMPARISON_FUNC.D3D11_COMPARISON_ALWAYS);
        _testLess = MakeDepth(enable: true, write: false, D3D11_COMPARISON_FUNC.D3D11_COMPARISON_LESS);
        _writeLess = MakeDepth(enable: true, write: true, D3D11_COMPARISON_FUNC.D3D11_COMPARISON_LESS);
        _testLessEqual = MakeDepth(enable: true, write: false, D3D11_COMPARISON_FUNC.D3D11_COMPARISON_LESS_EQUAL);
        _writeLessEqual = MakeDepth(enable: true, write: true, D3D11_COMPARISON_FUNC.D3D11_COMPARISON_LESS_EQUAL);
        _over = MakeBlend(D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA, D3D11_BLEND_OP.D3D11_BLEND_OP_ADD, enable: true);
        var rasterizer = new D3D11_RASTERIZER_DESC
        {
            FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID,
            CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE,
            DepthClipEnable = BOOL.TRUE,
            ScissorEnable = BOOL.TRUE,
        };
        ID3D11RasterizerState* state;
        backend.Check(backend.Device->CreateRasterizerState(&rasterizer, &state), "CreateRasterizerState");
        _rasterizer = state;
    }

    internal void Release()
    {
        Release(ref _rasterizer);
        Release(ref _over);
        Release(ref _writeLessEqual);
        Release(ref _testLessEqual);
        Release(ref _writeLess);
        Release(ref _testLess);
        Release(ref _none);
    }

    /// <summary>Makes a blend state whose source factor is 1, for every channel.</summary>
    internal ID3D11BlendState* MakeBlend(D3D11_BLEND destination, D3D11_BLEND_OP operation, bool enable)
    {
        var description = default(D3D11_BLEND_DESC);
        description.RenderTarget[0] = new D3D11_RENDER_TARGET_BLEND_DESC
        {
            BlendEnable = enable ? BOOL.TRUE : BOOL.FALSE,
            SrcBlend = D3D11_BLEND.D3D11_BLEND_ONE,
            DestBlend = destination,
            BlendOp = operation,
            SrcBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE,
            DestBlendAlpha = destination,
            BlendOpAlpha = operation,
            RenderTargetWriteMask = (byte)D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_ALL,
        };
        ID3D11BlendState* state;
        backend.Check(backend.Device->CreateBlendState(&description, &state), "CreateBlendState");
        return state;
    }

    internal ID3D11VertexShader* MakeVertexShader(ReadOnlySpan<byte> bytecode)
    {
        fixed (byte* code = bytecode)
        {
            ID3D11VertexShader* shader;
            backend.Check(backend.Device->CreateVertexShader(code, (nuint)bytecode.Length, null, &shader), "CreateVertexShader");
            return shader;
        }
    }

    internal ID3D11PixelShader* MakePixelShader(ReadOnlySpan<byte> bytecode)
    {
        fixed (byte* code = bytecode)
        {
            ID3D11PixelShader* shader;
            backend.Check(backend.Device->CreatePixelShader(code, (nuint)bytecode.Length, null, &shader), "CreatePixelShader");
            return shader;
        }
    }

    /// <summary>Makes a dynamic constant buffer of a size in bytes, a multiple of 16.</summary>
    internal ID3D11Buffer* MakeConstants(int size)
    {
        var description = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)size,
            Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
        };
        ID3D11Buffer* buffer;
        backend.Check(backend.Device->CreateBuffer(&description, null, &buffer), "CreateBuffer");
        return buffer;
    }

    /// <summary>Sets what the pipelines share: the viewport over the whole target, the rasterizer, and the triangle strip of a quad.</summary>
    internal void BindQuads(D3D11RenderTarget target)
    {
        var context = backend.Context;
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
    }

    internal static void Release<T>(ref T* pointer)
        where T : unmanaged
    {
        if (pointer != null)
        {
            _ = ((IUnknown*)pointer)->Release();
            pointer = null;
        }
    }

    private ID3D11DepthStencilState* MakeDepth(bool enable, bool write, D3D11_COMPARISON_FUNC comparison)
    {
        var description = new D3D11_DEPTH_STENCIL_DESC
        {
            DepthEnable = enable ? BOOL.TRUE : BOOL.FALSE,
            DepthWriteMask = write ? D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ALL : D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ZERO,
            DepthFunc = comparison,
        };
        ID3D11DepthStencilState* state;
        backend.Check(backend.Device->CreateDepthStencilState(&description, &state), "CreateDepthStencilState");
        return state;
    }
}
