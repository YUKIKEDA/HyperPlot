using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace HyperPlot.SegmentColors;

/// <summary>A segment record of Line.hlsl (20 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct Segment
{
    public Vector2 Start;
    public Vector2 End;
    public float Along;
}

[StructLayout(LayoutKind.Sequential)]
internal struct LineConstants
{
    public float InverseWidth;
    public float InverseHeight;
    public uint SegmentStart;
    public float HalfWidth;
    public float DashOn;
    public float DashOff;
    public float DashOffset;
    public uint Dashed;
    public Vector4 Color;
    public Vector4 Bounds;
}

[StructLayout(LayoutKind.Sequential)]
internal struct LayerConstants
{
    public float InverseWidth;
    public float InverseHeight;
    public float HalfWidth;
    public uint Parts;
}

/// <summary>
/// SPIKE (row R3e4, Issue #516): a device of its own, a BGRA8 target, the R8 coverage texture, today's three line passes
/// (the product's Line.hlsl, compiled at start) and the one-pass composite of SegmentColors.hlsl, with GPU timestamps
/// around the draws of a frame, read a few frames later. Not product code: every failure throws.
/// </summary>
internal sealed unsafe class Gpu : IDisposable
{
    private const int Sets = 8;

    private readonly int _width;
    private readonly int _height;
    private readonly nint[] _disjoint = new nint[Sets];
    private readonly nint[] _start = new nint[Sets];
    private readonly nint[] _end = new nint[Sets];
    private readonly long[] _frameOf = new long[Sets];
    private readonly bool[] _pending = new bool[Sets];
    private int _next;

    private ID3D11Device* _device;
    private ID3D11DeviceContext* _context;
    private ID3D11Texture2D* _target;
    private ID3D11RenderTargetView* _targetView;
    private ID3D11Texture2D* _staging;
    private ID3D11Texture2D* _coverage;
    private ID3D11RenderTargetView* _coverageTarget;
    private ID3D11ShaderResourceView* _coverageView;
    private ID3D11Buffer* _elements;
    private ID3D11ShaderResourceView* _elementView;
    private int _elementCapacity;
    private ID3D11Buffer* _segments;
    private ID3D11ShaderResourceView* _segmentView;
    private int _segmentCapacity;
    private ID3D11Buffer* _lineConstants;
    private ID3D11Buffer* _layerConstants;
    private ID3D11VertexShader* _segmentVs;
    private ID3D11VertexShader* _boundsVs;
    private ID3D11PixelShader* _coveragePs;
    private ID3D11PixelShader* _colorPs;
    private ID3D11PixelShader* _zeroPs;
    private ID3D11VertexShader* _partVs;
    private ID3D11PixelShader* _partPs;
    private ID3D11BlendState* _maxBlend;
    private ID3D11BlendState* _overBlend;
    private ID3D11BlendState* _writeBlend;
    private ID3D11RasterizerState* _rasterizer;

    public Gpu(bool warp, int width, int height)
    {
        (_width, _height) = (width, height);
        ID3D11Device* device;
        ID3D11DeviceContext* context;
        D3D_FEATURE_LEVEL level;
        var levels = stackalloc D3D_FEATURE_LEVEL[] { D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0 };
        Check(
            DirectX.D3D11CreateDevice(
                null,
                warp ? D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP : D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE,
                HMODULE.NULL,
                (uint)D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                levels,
                2,
                D3D11.D3D11_SDK_VERSION,
                &device,
                &level,
                &context),
            "D3D11CreateDevice");
        _device = device;
        _context = context;
        MakeTargets();
        MakeShaders();
        MakeStates();
        for (var i = 0; i < Sets; i++)
        {
            _disjoint[i] = (nint)MakeQuery(D3D11_QUERY.D3D11_QUERY_TIMESTAMP_DISJOINT);
            _start[i] = (nint)MakeQuery(D3D11_QUERY.D3D11_QUERY_TIMESTAMP);
            _end[i] = (nint)MakeQuery(D3D11_QUERY.D3D11_QUERY_TIMESTAMP);
        }
    }

    public int DrawCalls { get; private set; }

    private static void Check(HRESULT result, string call)
    {
        if (result.FAILED)
        {
            throw new InvalidOperationException($"{call} failed with 0x{(int)result:X8}.");
        }
    }

    private ID3D11Query* MakeQuery(D3D11_QUERY kind)
    {
        var description = new D3D11_QUERY_DESC { Query = kind };
        ID3D11Query* query;
        Check(_device->CreateQuery(&description, &query), "CreateQuery");
        return query;
    }

    private void MakeTargets()
    {
        var description = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)_width,
            Height = (uint)_height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC(1, 0),
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET,
        };
        ID3D11Texture2D* texture;
        Check(_device->CreateTexture2D(&description, null, &texture), "CreateTexture2D");
        _target = texture;
        ID3D11RenderTargetView* view;
        Check(_device->CreateRenderTargetView((ID3D11Resource*)_target, null, &view), "CreateRenderTargetView");
        _targetView = view;

        description.BindFlags = 0;
        description.Usage = D3D11_USAGE.D3D11_USAGE_STAGING;
        description.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
        Check(_device->CreateTexture2D(&description, null, &texture), "CreateTexture2D");
        _staging = texture;

        description.Format = DXGI_FORMAT.DXGI_FORMAT_R8_UNORM;
        description.Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT;
        description.CPUAccessFlags = 0;
        description.BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE);
        Check(_device->CreateTexture2D(&description, null, &texture), "CreateTexture2D");
        _coverage = texture;
        Check(_device->CreateRenderTargetView((ID3D11Resource*)_coverage, null, &view), "CreateRenderTargetView");
        _coverageTarget = view;
        ID3D11ShaderResourceView* resource;
        Check(_device->CreateShaderResourceView((ID3D11Resource*)_coverage, null, &resource), "CreateShaderResourceView");
        _coverageView = resource;
        var zero = stackalloc float[] { 0, 0, 0, 0 };
        _context->ClearRenderTargetView(_coverageTarget, zero);

        _lineConstants = MakeConstants((uint)sizeof(LineConstants));
        _layerConstants = MakeConstants((uint)sizeof(LayerConstants));
    }

    private ID3D11Buffer* MakeConstants(uint size)
    {
        var description = new D3D11_BUFFER_DESC
        {
            ByteWidth = size,
            Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
        };
        ID3D11Buffer* buffer;
        Check(_device->CreateBuffer(&description, null, &buffer), "CreateBuffer");
        return buffer;
    }

    private static byte[] Compile(string file, string entry, string profile)
    {
        var path = Path.Combine(AppContext.BaseDirectory, file);
        var source = File.ReadAllBytes(path);
        var name = Encoding.ASCII.GetBytes(file + "\0");
        var entryBytes = Encoding.ASCII.GetBytes(entry + "\0");
        var profileBytes = Encoding.ASCII.GetBytes(profile + "\0");
        ID3DBlob* code = null;
        ID3DBlob* errors = null;
        HRESULT result;
        fixed (byte* s = source)
        fixed (byte* n = name)
        fixed (byte* e = entryBytes)
        fixed (byte* p = profileBytes)
        {
            // The product's generator compiles with /O3 (D3DCOMPILE_OPTIMIZATION_LEVEL3).
            result = DirectX.D3DCompile(s, (nuint)source.Length, (sbyte*)n, null, null, (sbyte*)e, (sbyte*)p, 1u << 15, 0, &code, &errors);
        }

        if (result.FAILED)
        {
            var message = errors != null ? Marshal.PtrToStringAnsi((nint)errors->GetBufferPointer()) : "";
            throw new InvalidOperationException($"D3DCompile {file} {entry}: {message}");
        }

        if (errors != null)
        {
            _ = errors->Release();
        }

        var bytes = new ReadOnlySpan<byte>(code->GetBufferPointer(), (int)code->GetBufferSize()).ToArray();
        _ = code->Release();
        return bytes;
    }

    private ID3D11VertexShader* Vertex(string file, string entry)
    {
        var code = Compile(file, entry, "vs_5_0");
        ID3D11VertexShader* shader;
        fixed (byte* c = code)
        {
            Check(_device->CreateVertexShader(c, (nuint)code.Length, null, &shader), "CreateVertexShader");
        }

        return shader;
    }

    private ID3D11PixelShader* Pixel(string file, string entry)
    {
        var code = Compile(file, entry, "ps_5_0");
        ID3D11PixelShader* shader;
        fixed (byte* c = code)
        {
            Check(_device->CreatePixelShader(c, (nuint)code.Length, null, &shader), "CreatePixelShader");
        }

        return shader;
    }

    private void MakeShaders()
    {
        _segmentVs = Vertex("Line.hlsl", "SegmentVS");
        _boundsVs = Vertex("Line.hlsl", "BoundsVS");
        _coveragePs = Pixel("Line.hlsl", "CoveragePS");
        _colorPs = Pixel("Line.hlsl", "ColorPS");
        _zeroPs = Pixel("Line.hlsl", "ZeroPS");
        _partVs = Vertex("SegmentColors.hlsl", "PartVS");
        _partPs = Pixel("SegmentColors.hlsl", "PartPS");
    }

    private ID3D11BlendState* Blend(D3D11_BLEND source, D3D11_BLEND destination, D3D11_BLEND_OP operation, bool enable)
    {
        var description = default(D3D11_BLEND_DESC);
        description.RenderTarget[0] = new D3D11_RENDER_TARGET_BLEND_DESC
        {
            BlendEnable = enable ? BOOL.TRUE : BOOL.FALSE,
            SrcBlend = source,
            DestBlend = destination,
            BlendOp = operation,
            SrcBlendAlpha = source,
            DestBlendAlpha = destination,
            BlendOpAlpha = operation,
            RenderTargetWriteMask = (byte)D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_ALL,
        };
        ID3D11BlendState* state;
        Check(_device->CreateBlendState(&description, &state), "CreateBlendState");
        return state;
    }

    private void MakeStates()
    {
        _maxBlend = Blend(D3D11_BLEND.D3D11_BLEND_ONE, D3D11_BLEND.D3D11_BLEND_ONE, D3D11_BLEND_OP.D3D11_BLEND_OP_MAX, true);
        _overBlend = Blend(D3D11_BLEND.D3D11_BLEND_ONE, D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA, D3D11_BLEND_OP.D3D11_BLEND_OP_ADD, true);
        _writeBlend = Blend(D3D11_BLEND.D3D11_BLEND_ONE, D3D11_BLEND.D3D11_BLEND_ZERO, D3D11_BLEND_OP.D3D11_BLEND_OP_ADD, false);
        var rasterizer = new D3D11_RASTERIZER_DESC
        {
            FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID,
            CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE,
            DepthClipEnable = BOOL.TRUE,
            ScissorEnable = BOOL.TRUE,
        };
        ID3D11RasterizerState* state;
        Check(_device->CreateRasterizerState(&rasterizer, &state), "CreateRasterizerState");
        _rasterizer = state;
    }

    private void Upload<T>(ReadOnlySpan<T> records, ref ID3D11Buffer* buffer, ref ID3D11ShaderResourceView* view, ref int capacity)
        where T : unmanaged
    {
        if (records.Length > capacity)
        {
            if (view != null)
            {
                _ = view->Release();
                _ = buffer->Release();
            }

            var made = Math.Max(records.Length, 256);
            var description = new D3D11_BUFFER_DESC
            {
                ByteWidth = (uint)(made * sizeof(T)),
                Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
                CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
                MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_BUFFER_STRUCTURED,
                StructureByteStride = (uint)sizeof(T),
            };
            ID3D11Buffer* b;
            Check(_device->CreateBuffer(&description, null, &b), "CreateBuffer");
            buffer = b;
            var viewDescription = new D3D11_SHADER_RESOURCE_VIEW_DESC
            {
                Format = DXGI_FORMAT.DXGI_FORMAT_UNKNOWN,
                ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_BUFFER,
            };
            viewDescription.Buffer.FirstElement = 0;
            viewDescription.Buffer.NumElements = (uint)made;
            ID3D11ShaderResourceView* v;
            Check(_device->CreateShaderResourceView((ID3D11Resource*)buffer, &viewDescription, &v), "CreateShaderResourceView");
            view = v;
            capacity = made;
        }

        D3D11_MAPPED_SUBRESOURCE mapped;
        Check(_context->Map((ID3D11Resource*)buffer, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped), "Map");
        records.CopyTo(new Span<T>(mapped.pData, capacity));
        _context->Unmap((ID3D11Resource*)buffer, 0);
    }

    private void Write<T>(ID3D11Buffer* buffer, in T value)
        where T : unmanaged
    {
        D3D11_MAPPED_SUBRESOURCE mapped;
        Check(_context->Map((ID3D11Resource*)buffer, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped), "Map");
        *(T*)mapped.pData = value;
        _context->Unmap((ID3D11Resource*)buffer, 0);
    }

    private void Common()
    {
        var viewport = new D3D11_VIEWPORT { Width = _width, Height = _height, MaxDepth = 1 };
        _context->RSSetViewports(1, &viewport);
        _context->RSSetState(_rasterizer);
        var scissor = new RECT(0, 0, _width, _height);
        _context->RSSetScissorRects(1, &scissor);
        _context->IASetInputLayout(null);
        _context->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
    }

    public void Clear()
    {
        var white = stackalloc float[] { 1, 1, 1, 1 };
        _context->ClearRenderTargetView(_targetView, white);
    }

    /// <summary>The candidate: the layer's elements in one instanced draw, over the target in record order.</summary>
    public void DrawOwner(Scene scene)
    {
        Upload<Element>(scene.Elements, ref _elements, ref _elementView, ref _elementCapacity);
        Write(_layerConstants, new LayerConstants
        {
            InverseWidth = 1f / _width,
            InverseHeight = 1f / _height,
            HalfWidth = scene.LineWidth / 2,
            Parts = (uint)scene.Parts,
        });
        Common();
        var constants = _layerConstants;
        _context->VSSetConstantBuffers(0, 1, &constants);
        _context->PSSetConstantBuffers(0, 1, &constants);
        var view = _elementView;
        _context->VSSetShaderResources(0, 1, &view);
        _context->PSSetShaderResources(0, 1, &view);
        var target = _targetView;
        _context->OMSetRenderTargets(1, &target, null);
        _context->OMSetBlendState(_overBlend, null, 0xFFFFFFFF);
        _context->VSSetShader(_partVs, null, 0);
        _context->PSSetShader(_partPs, null, 0);
        _context->DrawInstanced(4, (uint)(scene.Elements.Length * scene.Parts), 0, 0);
        DrawCalls = 1;
        ID3D11ShaderResourceView* none = null;
        _context->VSSetShaderResources(0, 1, &none);
        _context->PSSetShaderResources(0, 1, &none);
        _context->OMSetRenderTargets(0, null, null);
    }

    /// <summary>Today's path: one polyline of these segments in one color, through the three passes of design §5.3.</summary>
    public void DrawToday(ReadOnlySpan<Segment> segments, float lineWidth, Vector4 premultiplied)
    {
        Upload(segments, ref _segments, ref _segmentView, ref _segmentCapacity);
        var min = new Vector2(float.MaxValue);
        var max = new Vector2(float.MinValue);
        foreach (var s in segments)
        {
            min = Vector2.Min(min, Vector2.Min(s.Start, s.End));
            max = Vector2.Max(max, Vector2.Max(s.Start, s.End));
        }

        var reach = (lineWidth / 2) + 1;
        var bounds = new Vector4(
            MathF.Max(min.X - reach, 0), MathF.Max(min.Y - reach, 0), MathF.Min(max.X + reach, _width), MathF.Min(max.Y + reach, _height));
        Write(_lineConstants, new LineConstants
        {
            InverseWidth = 1f / _width,
            InverseHeight = 1f / _height,
            HalfWidth = lineWidth / 2,
            Color = premultiplied,
            Bounds = bounds,
        });
        Common();
        var constants = _lineConstants;
        _context->VSSetConstantBuffers(0, 1, &constants);
        _context->PSSetConstantBuffers(0, 1, &constants);
        var segmentView = _segmentView;
        _context->VSSetShaderResources(0, 1, &segmentView);
        ID3D11ShaderResourceView* none = null;
        var coverageTarget = _coverageTarget;
        var colorTarget = _targetView;
        var coverageView = _coverageView;

        _context->OMSetRenderTargets(1, &coverageTarget, null);
        _context->OMSetBlendState(_maxBlend, null, 0xFFFFFFFF);
        _context->VSSetShader(_segmentVs, null, 0);
        _context->PSSetShader(_coveragePs, null, 0);
        _context->DrawInstanced(4, (uint)segments.Length, 0, 0);

        _context->OMSetRenderTargets(1, &colorTarget, null);
        _context->OMSetBlendState(_overBlend, null, 0xFFFFFFFF);
        _context->VSSetShader(_boundsVs, null, 0);
        _context->PSSetShader(_colorPs, null, 0);
        _context->PSSetShaderResources(0, 1, &coverageView);
        _context->Draw(4, 0);

        _context->PSSetShaderResources(0, 1, &none);
        _context->OMSetRenderTargets(1, &coverageTarget, null);
        _context->OMSetBlendState(_writeBlend, null, 0xFFFFFFFF);
        _context->PSSetShader(_zeroPs, null, 0);
        _context->Draw(4, 0);
        DrawCalls = 3;
        _context->VSSetShaderResources(0, 1, &none);
        _context->OMSetRenderTargets(0, null, null);
    }

    /// <summary>Reads the target back as RGBA bytes (waits for the GPU).</summary>
    public byte[] Read()
    {
        _context->CopyResource((ID3D11Resource*)_staging, (ID3D11Resource*)_target);
        D3D11_MAPPED_SUBRESOURCE mapped;
        Check(_context->Map((ID3D11Resource*)_staging, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped), "Map");
        var image = new byte[_width * _height * 4];
        for (var y = 0; y < _height; y++)
        {
            var row = (byte*)mapped.pData + (y * mapped.RowPitch);
            for (var x = 0; x < _width; x++)
            {
                var i = ((y * _width) + x) * 4;
                image[i] = row[(x * 4) + 2];
                image[i + 1] = row[(x * 4) + 1];
                image[i + 2] = row[x * 4];
                image[i + 3] = row[(x * 4) + 3];
            }
        }

        _context->Unmap((ID3D11Resource*)_staging, 0);
        return image;
    }

    /// <summary>Opens a timed frame: the disjoint query and the start stamp. Returns false when the ring is full.</summary>
    public bool Begin(long frame)
    {
        var set = _next;
        if (_pending[set])
        {
            return false;
        }

        _context->Begin((ID3D11Asynchronous*)_disjoint[set]);
        _context->End((ID3D11Asynchronous*)_start[set]);
        _frameOf[set] = frame;
        return true;
    }

    public void End()
    {
        var set = _next;
        _context->End((ID3D11Asynchronous*)_end[set]);
        _context->End((ID3D11Asynchronous*)_disjoint[set]);
        _pending[set] = true;
        _next = (_next + 1) % Sets;
        _context->Flush();
    }

    public void Flush() => _context->Flush();

    /// <summary>Reads the finished frames oldest first, without waiting unless asked; returns (frame, ms) pairs.</summary>
    public void Poll(List<(long Frame, double Ms)> into, bool wait)
    {
        for (var k = 0; k < Sets; k++)
        {
            var set = (_next + k) % Sets;
            if (!_pending[set])
            {
                continue;
            }

            D3D11_QUERY_DATA_TIMESTAMP_DISJOINT info;
            ulong start = 0, end = 0;
            var flags = (uint)D3D11_ASYNC_GETDATA_FLAG.D3D11_ASYNC_GETDATA_DONOTFLUSH;
            while (true)
            {
                var ready = _context->GetData((ID3D11Asynchronous*)_disjoint[set], &info, (uint)sizeof(D3D11_QUERY_DATA_TIMESTAMP_DISJOINT), flags) == S.S_OK
                    && _context->GetData((ID3D11Asynchronous*)_start[set], &start, 8, flags) == S.S_OK
                    && _context->GetData((ID3D11Asynchronous*)_end[set], &end, 8, flags) == S.S_OK;
                if (ready)
                {
                    break;
                }

                if (!wait)
                {
                    return;
                }

                Thread.SpinWait(1000);
            }

            _pending[set] = false;
            if (!info.Disjoint && info.Frequency != 0)
            {
                into.Add((_frameOf[set], (end - start) * 1000.0 / info.Frequency));
            }
        }
    }

    public void Dispose()
    {
        static void Release<T>(ref T* p)
            where T : unmanaged
        {
            if (p != null)
            {
                _ = ((IUnknown*)p)->Release();
                p = null;
            }
        }

        for (var i = 0; i < Sets; i++)
        {
            _ = ((IUnknown*)_disjoint[i])->Release();
            _ = ((IUnknown*)_start[i])->Release();
            _ = ((IUnknown*)_end[i])->Release();
        }

        Release(ref _rasterizer);
        Release(ref _writeBlend);
        Release(ref _overBlend);
        Release(ref _maxBlend);
        Release(ref _partPs);
        Release(ref _partVs);
        Release(ref _zeroPs);
        Release(ref _colorPs);
        Release(ref _coveragePs);
        Release(ref _boundsVs);
        Release(ref _segmentVs);
        Release(ref _layerConstants);
        Release(ref _lineConstants);
        Release(ref _segmentView);
        Release(ref _segments);
        Release(ref _elementView);
        Release(ref _elements);
        Release(ref _coverageView);
        Release(ref _coverageTarget);
        Release(ref _coverage);
        Release(ref _staging);
        Release(ref _targetView);
        Release(ref _target);
        Release(ref _context);
        Release(ref _device);
    }
}
