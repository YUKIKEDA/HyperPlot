using System.Numerics;
using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace HyperPlot.PolarPoints;

/// <summary>The vertex shader that places the resident points.</summary>
internal enum Variant
{
    /// <summary>The product's cartesian ResidentMarkerVS.</summary>
    Cartesian,

    /// <summary>sincos of θ in float32.</summary>
    Sincos,

    /// <summary>sincos of the angle reduced to [−π, π) through turns.</summary>
    Turns,

    /// <summary>The CPU's double table at the whole angle pixels, interpolated linearly.</summary>
    Table,

    /// <summary>The CPU's double table at ⌊a⌋, turned by the fraction's angle.</summary>
    Rotate,

    /// <summary>
    /// The product's cartesian ResidentMarkerVS over the polar points' target points, placed by the CPU in double, in the
    /// polar points' order: the same pixels as the polar variants with no polar map in the vertex shader.
    /// </summary>
    Control,
}

/// <summary>Takes the GPU time of a frame's points, in milliseconds.</summary>
internal delegate void TimedHandler(long frame, double clear, double points);

/// <summary>The <c>ResidentMarkers</c> constant buffer of Markers.hlsl, 64 bytes.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ResidentConstants
{
    public Vector2 InverseSize;
    public uint Cells;
    public uint Highlight;
    public float Size;
    public uint Kind;
    public uint Swap;
    public uint First;
    public Vector4 Color;
    public Vector2 ClampLow;
    public Vector2 ClampHigh;
}

/// <summary>The <c>Polar</c> constant buffer of Polar.hlsl, 48 bytes.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct PolarConstants
{
    public Vector2 Center;
    public float Inner;
    public float Outer;
    public float Sigma;
    public float Start;
    public float Turn;
    public float StartTurns;
    public float InverseLength;
    public uint Length;
    public uint ThetaIsY;
    public uint Unused;
}

/// <summary>A marker of the CPU path (Markers.hlsl, Marker), 32 bytes.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct MarkerInstance
{
    public Vector2 Center;
    public float Size;
    public uint Kind;
    public Vector4 Color;
}

/// <summary>
/// SPIKE (row R3e2, Issue #514): a D3D11 device of its own, the pages of resident points, the frame's cells, the angle table,
/// a B8G8R8A8 target, the product's resident and CPU-path marker shaders and the polar variants, a stream output that reads
/// back the centers a vertex shader makes, and GPU timestamps. Not product code: no device-loss handling, every failure throws.
/// </summary>
internal sealed unsafe class Gpu : IDisposable
{
    private const int Sets = 8;
    private const int CellCount = PointData.Grid * PointData.Grid;
    private const int MaxMarkers = 1 << 20;

    private readonly int _width;
    private readonly int _height;
    private readonly nint[] _disjoint = new nint[Sets];
    private readonly nint[] _stamps = new nint[Sets * 3];
    private readonly long[] _setFrame = new long[Sets];
    private readonly bool[] _pending = new bool[Sets];
    private readonly nint[] _vertexShaders = new nint[6];
    private readonly nint[] _streamShaders = new nint[6];
    private readonly List<(nint Buffer, nint View, int Count)> _pages = [];
    private readonly List<(nint Buffer, nint View, int Count)> _control = [];
    private int _nextSet;

    private ID3D11Device* _device;
    private ID3D11DeviceContext* _context;
    private ID3D11Texture2D* _target;
    private ID3D11RenderTargetView* _targetView;
    private ID3D11Texture2D* _staging;
    private ID3D11Buffer* _cells;
    private ID3D11ShaderResourceView* _cellView;
    private ID3D11Buffer* _table;
    private ID3D11ShaderResourceView* _tableView;
    private ID3D11Buffer* _residentConstants;
    private ID3D11Buffer* _polarConstants;
    private ID3D11Buffer* _markerConstants;
    private ID3D11Buffer* _markers;
    private ID3D11ShaderResourceView* _markerView;
    private ID3D11Buffer* _stream;
    private ID3D11Buffer* _streamStaging;
    private int _streamCapacity;
    private ID3D11PixelShader* _residentPS;
    private ID3D11VertexShader* _markerVS;
    private ID3D11PixelShader* _markerPS;
    private ID3D11BlendState* _over;
    private ID3D11RasterizerState* _rasterizer;

    public Gpu(bool warp, int width, int height)
    {
        (_width, _height, IsWarp) = (width, height, warp);
        try
        {
            MakeDevice(warp);
            MakeTargets();
            MakeBuffers();
            MakeShaders();
            MakeStates();
            MakeTimer();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public bool IsWarp { get; }

    /// <summary>Puts the points on the GPU, a buffer a page of <see cref="PointData.PagePoints"/>, replacing those there.</summary>
    /// <remarks>
    /// The <see cref="Variant.Control"/> draws its own points, set apart: the target points of the polar points, placed as
    /// cartesian points in the same order.
    /// </remarks>
    public void SetPoints(PointData data, bool control = false)
    {
        var pages = control ? _control : _pages;
        ReleasePages(pages);
        var points = data.Points.AsSpan();
        for (var start = 0; start < points.Length; start += PointData.PagePoints)
        {
            var page = points.Slice(start, Math.Min(PointData.PagePoints, points.Length - start));
            var buffer = MakeStructured(page, sizeof(Resident), immutable: true);
            pages.Add(((nint)buffer, (nint)MakeView(buffer, page.Length), page.Length));
        }
    }

    /// <summary>Puts the angle table on the GPU, replacing the one there.</summary>
    public void SetTable(ReadOnlySpan<Vector2> table)
    {
        Release(ref _tableView);
        Release(ref _table);
        _table = MakeStructured(table, sizeof(Vector2), immutable: true);
        _tableView = MakeView(_table, table.Length);
    }

    /// <summary>Sends the frame's cells and constants.</summary>
    public void SetFrame(ReadOnlySpan<CellRecord> cells, in ResidentConstants resident, in PolarConstants polar)
    {
        Write(_cells, cells);
        var one = resident;
        Write(_residentConstants, new ReadOnlySpan<ResidentConstants>(&one, 1));
        var other = polar;
        Write(_polarConstants, new ReadOnlySpan<PolarConstants>(&other, 1));
    }

    /// <summary>
    /// Records one frame: a clear, then the points of every page with the variant's vertex shader and the product's resident
    /// pixel shader, one draw a page, with a timestamp at the start, after the clear, and after the draws. Nothing waits for
    /// the GPU. The cells and the constants are the last <see cref="SetFrame"/>'s.
    /// </summary>
    public void Draw(Variant variant, long frame)
    {
        var set = BeginTimer(frame);
        var context = _context;
        var white = stackalloc float[] { 1, 1, 1, 1 };
        context->ClearRenderTargetView(_targetView, white);
        Stamp(set, 1);
        BindResident(variant);
        context->PSSetShader(_residentPS, null, 0);
        var targetView = _targetView;
        context->OMSetRenderTargets(1, &targetView, null);
        foreach (var (_, view, count) in variant == Variant.Control ? _control : _pages)
        {
            var pageView = (ID3D11ShaderResourceView*)view;
            context->VSSetShaderResources(1, 1, &pageView);
            context->DrawInstanced(4, (uint)count, 0, 0);
        }

        Stamp(set, 2);
        EndTimer(set);
        Unbind();
        context->Flush();
    }

    /// <summary>
    /// Runs the variant's vertex shader once a point, through a stream output and no rasterizer, and returns the center it
    /// made for each point in the points' order: NaN for a point it does not draw.
    /// </summary>
    public Vector2[] Capture(Variant variant, int count)
    {
        if (count > _streamCapacity)
        {
            Release(ref _streamStaging);
            Release(ref _stream);
            var description = new D3D11_BUFFER_DESC
            {
                ByteWidth = (uint)(count * sizeof(Vector2)),
                Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_STREAM_OUTPUT,
            };
            ID3D11Buffer* buffer;
            Check(_device->CreateBuffer(&description, null, &buffer), "CreateBuffer");
            _stream = buffer;
            description.Usage = D3D11_USAGE.D3D11_USAGE_STAGING;
            description.BindFlags = 0;
            description.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
            Check(_device->CreateBuffer(&description, null, &buffer), "CreateBuffer");
            _streamStaging = buffer;
            _streamCapacity = count;
        }

        var context = _context;
        BindResident(variant);
        context->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D11_PRIMITIVE_TOPOLOGY_POINTLIST);
        context->GSSetShader((ID3D11GeometryShader*)_streamShaders[(int)variant], null, 0);
        context->PSSetShader(null, null, 0);
        var stream = _stream;
        var offset = 0u;
        context->SOSetTargets(1, &stream, &offset);
        foreach (var (_, view, pageCount) in variant == Variant.Control ? _control : _pages)
        {
            var pageView = (ID3D11ShaderResourceView*)view;
            context->VSSetShaderResources(1, 1, &pageView);
            context->DrawInstanced(1, (uint)pageCount, 0, 0);
        }

        ID3D11Buffer* none = null;
        context->SOSetTargets(1, &none, &offset);
        context->GSSetShader(null, null, 0);
        Unbind();
        context->CopyResource((ID3D11Resource*)_streamStaging, (ID3D11Resource*)_stream);
        D3D11_MAPPED_SUBRESOURCE mapped;
        Check(context->Map((ID3D11Resource*)_streamStaging, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped), "Map");
        try
        {
            return new ReadOnlySpan<Vector2>(mapped.pData, count).ToArray();
        }
        finally
        {
            context->Unmap((ID3D11Resource*)_streamStaging, 0);
        }
    }

    /// <summary>Clears and draws markers of the CPU path (the product's MarkerVS and MarkerPS) in one draw, and waits for it.</summary>
    public void DrawMarkers(ReadOnlySpan<MarkerInstance> markers)
    {
        if (markers.Length > MaxMarkers)
        {
            throw new ArgumentException($"At most {MaxMarkers} markers.", nameof(markers));
        }

        Write(_markers, markers);
        var constants = stackalloc float[4];
        constants[0] = 1f / _width;
        constants[1] = 1f / _height;
        ((uint*)constants)[2] = 0;
        ((uint*)constants)[3] = 0;
        Write(_markerConstants, new ReadOnlySpan<float>(constants, 4));
        var context = _context;
        var white = stackalloc float[] { 1, 1, 1, 1 };
        context->ClearRenderTargetView(_targetView, white);
        SetCommon();
        var buffer = _markerConstants;
        context->VSSetConstantBuffers(0, 1, &buffer);
        var view = _markerView;
        context->VSSetShaderResources(0, 1, &view);
        context->VSSetShader(_markerVS, null, 0);
        context->PSSetShader(_markerPS, null, 0);
        var targetView = _targetView;
        context->OMSetRenderTargets(1, &targetView, null);
        context->DrawInstanced(4, (uint)markers.Length, 0, 0);
        ID3D11ShaderResourceView* noView = null;
        context->VSSetShaderResources(0, 1, &noView);
        context->OMSetRenderTargets(0, null, null);
    }

    /// <summary>Reads every timed frame that is done, oldest first, without waiting, or waiting for all when asked.</summary>
    public void Poll(TimedHandler timed, bool wait)
    {
        var stamps = stackalloc ulong[3];
        for (var k = 0; k < Sets; k++)
        {
            var set = (_nextSet + k) % Sets;
            if (!_pending[set])
            {
                continue;
            }

            D3D11_QUERY_DATA_TIMESTAMP_DISJOINT info;
            var flags = (uint)D3D11_ASYNC_GETDATA_FLAG.D3D11_ASYNC_GETDATA_DONOTFLUSH;
            while (!Ready(set, &info, stamps, flags))
            {
                if (!wait)
                {
                    return;
                }

                Thread.SpinWait(1000);
            }

            _pending[set] = false;
            if (info.Disjoint || info.Frequency == 0)
            {
                continue;
            }

            timed(_setFrame[set], (stamps[1] - stamps[0]) * 1000.0 / info.Frequency, (stamps[2] - stamps[1]) * 1000.0 / info.Frequency);
        }
    }

    /// <summary>Copies the target to the staging texture, waits for it, and returns its BGRA8 rows, packed.</summary>
    public byte[] Read()
    {
        _context->CopyResource((ID3D11Resource*)_staging, (ID3D11Resource*)_target);
        D3D11_MAPPED_SUBRESOURCE mapped;
        Check(_context->Map((ID3D11Resource*)_staging, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped), "Map");
        var pixels = new byte[_width * _height * 4];
        try
        {
            var rowBytes = _width * 4;
            var source = new ReadOnlySpan<byte>(mapped.pData, (int)(mapped.RowPitch * (uint)(_height - 1)) + rowBytes);
            for (var y = 0; y < _height; y++)
            {
                source.Slice((int)(y * mapped.RowPitch), rowBytes).CopyTo(pixels.AsSpan(y * rowBytes, rowBytes));
            }
        }
        finally
        {
            _context->Unmap((ID3D11Resource*)_staging, 0);
        }

        return pixels;
    }

    public void Dispose()
    {
        for (var i = 0; i < _stamps.Length; i++)
        {
            ReleaseNint(ref _stamps[i]);
        }

        for (var i = 0; i < Sets; i++)
        {
            ReleaseNint(ref _disjoint[i]);
        }

        for (var i = 0; i < _vertexShaders.Length; i++)
        {
            ReleaseNint(ref _vertexShaders[i]);
            ReleaseNint(ref _streamShaders[i]);
        }

        ReleasePages(_pages);
        ReleasePages(_control);
        Release(ref _rasterizer);
        Release(ref _over);
        Release(ref _markerPS);
        Release(ref _markerVS);
        Release(ref _residentPS);
        Release(ref _streamStaging);
        Release(ref _stream);
        Release(ref _markerView);
        Release(ref _markers);
        Release(ref _markerConstants);
        Release(ref _polarConstants);
        Release(ref _residentConstants);
        Release(ref _tableView);
        Release(ref _table);
        Release(ref _cellView);
        Release(ref _cells);
        Release(ref _staging);
        Release(ref _targetView);
        Release(ref _target);
        if (_context != null)
        {
            _context->ClearState();
            Release(ref _context);
        }

        Release(ref _device);
    }

    private static void Check(HRESULT result, string call)
    {
        if (result.FAILED)
        {
            throw new InvalidOperationException($"{call} failed with 0x{result.Value:X8}.") { HResult = result.Value };
        }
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

    private static void ReleaseNint(ref nint pointer)
    {
        if (pointer != 0)
        {
            _ = ((IUnknown*)pointer)->Release();
            pointer = 0;
        }
    }

    // What the resident runs share, as D3D11ResidentMarkerPipeline.Bind sets it, and the variant's vertex shader.
    private void BindResident(Variant variant)
    {
        var context = _context;
        SetCommon();
        var resident = _residentConstants;
        context->VSSetConstantBuffers(1, 1, &resident);
        context->PSSetConstantBuffers(1, 1, &resident);
        var polar = _polarConstants;
        context->VSSetConstantBuffers(2, 1, &polar);
        var cellView = _cellView;
        context->VSSetShaderResources(2, 1, &cellView);
        var tableView = _tableView;
        context->VSSetShaderResources(5, 1, &tableView);
        context->VSSetShader((ID3D11VertexShader*)_vertexShaders[(int)variant], null, 0);
    }

    private void SetCommon()
    {
        var context = _context;
        var viewport = new D3D11_VIEWPORT
        {
            Width = _width,
            Height = _height,
            MaxDepth = 1,
        };
        context->RSSetViewports(1, &viewport);
        context->RSSetState(_rasterizer);
        var scissor = new RECT(0, 0, _width, _height);
        context->RSSetScissorRects(1, &scissor);
        context->IASetInputLayout(null);
        context->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
        context->OMSetBlendState(_over, null, 0xFFFFFFFF);
    }

    private void Unbind()
    {
        var context = _context;
        ID3D11ShaderResourceView* noView = null;
        for (var slot = 0u; slot < 6; slot++)
        {
            context->VSSetShaderResources(slot, 1, &noView);
        }

        context->OMSetRenderTargets(0, null, null);
    }

    private void Write<T>(ID3D11Buffer* buffer, ReadOnlySpan<T> values)
        where T : unmanaged
    {
        D3D11_MAPPED_SUBRESOURCE mapped;
        Check(_context->Map((ID3D11Resource*)buffer, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped), "Map");
        values.CopyTo(new Span<T>(mapped.pData, values.Length));
        _context->Unmap((ID3D11Resource*)buffer, 0);
    }

    private void MakeDevice(bool warp)
    {
        var levels = stackalloc D3D_FEATURE_LEVEL[] { D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0 };
        ID3D11Device* device;
        ID3D11DeviceContext* context;
        D3D_FEATURE_LEVEL level;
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
                &context
            ),
            "D3D11CreateDevice"
        );
        _device = device;
        _context = context;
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
        ID3D11RenderTargetView* targetView;
        Check(_device->CreateRenderTargetView((ID3D11Resource*)_target, null, &targetView), "CreateRenderTargetView");
        _targetView = targetView;
        description.Usage = D3D11_USAGE.D3D11_USAGE_STAGING;
        description.BindFlags = 0;
        description.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
        Check(_device->CreateTexture2D(&description, null, &texture), "CreateTexture2D");
        _staging = texture;
    }

    private void MakeBuffers()
    {
        _cells = MakeDynamicStructured(CellCount, sizeof(CellRecord));
        _cellView = MakeView(_cells, CellCount);
        _markers = MakeDynamicStructured(MaxMarkers, sizeof(MarkerInstance));
        _markerView = MakeView(_markers, MaxMarkers);
        _residentConstants = MakeConstants(sizeof(ResidentConstants));
        _polarConstants = MakeConstants(sizeof(PolarConstants));
        _markerConstants = MakeConstants(16);
        SetTable([Vector2.Zero]);
    }

    private ID3D11Buffer* MakeConstants(int bytes)
    {
        var description = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)bytes,
            Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
        };
        ID3D11Buffer* buffer;
        Check(_device->CreateBuffer(&description, null, &buffer), "CreateBuffer");
        return buffer;
    }

    private ID3D11Buffer* MakeDynamicStructured(int count, int stride)
    {
        var description = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)(count * stride),
            Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
            MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_BUFFER_STRUCTURED,
            StructureByteStride = (uint)stride,
        };
        ID3D11Buffer* buffer;
        Check(_device->CreateBuffer(&description, null, &buffer), "CreateBuffer");
        return buffer;
    }

    private ID3D11Buffer* MakeStructured<T>(ReadOnlySpan<T> values, int stride, bool immutable)
        where T : unmanaged
    {
        var description = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)(values.Length * stride),
            Usage = immutable ? D3D11_USAGE.D3D11_USAGE_IMMUTABLE : D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
            MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_BUFFER_STRUCTURED,
            StructureByteStride = (uint)stride,
        };
        ID3D11Buffer* buffer;
        fixed (T* data = values)
        {
            var initial = new D3D11_SUBRESOURCE_DATA { pSysMem = data };
            Check(_device->CreateBuffer(&description, &initial, &buffer), "CreateBuffer");
        }

        return buffer;
    }

    private ID3D11ShaderResourceView* MakeView(ID3D11Buffer* buffer, int count)
    {
        var view = new D3D11_SHADER_RESOURCE_VIEW_DESC
        {
            Format = DXGI_FORMAT.DXGI_FORMAT_UNKNOWN,
            ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_BUFFER,
        };
        view.Buffer.FirstElement = 0;
        view.Buffer.NumElements = (uint)count;
        ID3D11ShaderResourceView* resourceView;
        Check(_device->CreateShaderResourceView((ID3D11Resource*)buffer, &view, &resourceView), "CreateShaderResourceView");
        return resourceView;
    }

    private void MakeShaders()
    {
        ReadOnlySpan<byte> cartesian = Shaders.ResidentMarkerVS;
        MakeVertex(Variant.Cartesian, cartesian);
        MakeVertex(Variant.Control, cartesian);
        MakeVertex(Variant.Sincos, Shaders.PolarSincosVS);
        MakeVertex(Variant.Turns, Shaders.PolarTurnsVS);
        MakeVertex(Variant.Table, Shaders.PolarTableVS);
        MakeVertex(Variant.Rotate, Shaders.PolarRotateVS);
        fixed (byte* code = Shaders.MarkerVS)
        {
            ID3D11VertexShader* shader;
            Check(_device->CreateVertexShader(code, (nuint)Shaders.MarkerVS.Length, null, &shader), "CreateVertexShader");
            _markerVS = shader;
        }

        _residentPS = MakePixel(Shaders.ResidentMarkerPS);
        _markerPS = MakePixel(Shaders.MarkerPS);
    }

    // The vertex shader, and a stream output over its CENTER for Capture: a geometry shader made from a vertex shader's
    // bytecode streams that shader's outputs.
    private void MakeVertex(Variant variant, ReadOnlySpan<byte> bytes)
    {
        fixed (byte* code = bytes)
        {
            ID3D11VertexShader* shader;
            Check(_device->CreateVertexShader(code, (nuint)bytes.Length, null, &shader), "CreateVertexShader");
            _vertexShaders[(int)variant] = (nint)shader;
            var name = "CENTER\0"u8;
            fixed (byte* semantic = name)
            {
                var entry = new D3D11_SO_DECLARATION_ENTRY
                {
                    Stream = 0,
                    SemanticName = (sbyte*)semantic,
                    SemanticIndex = 0,
                    StartComponent = 0,
                    ComponentCount = 2,
                    OutputSlot = 0,
                };
                var stride = (uint)sizeof(Vector2);
                ID3D11GeometryShader* stream;
                Check(
                    _device->CreateGeometryShaderWithStreamOutput(
                        code,
                        (nuint)bytes.Length,
                        &entry,
                        1,
                        &stride,
                        1,
                        D3D11.D3D11_SO_NO_RASTERIZED_STREAM,
                        null,
                        &stream
                    ),
                    "CreateGeometryShaderWithStreamOutput"
                );
                _streamShaders[(int)variant] = (nint)stream;
            }
        }
    }

    private ID3D11PixelShader* MakePixel(ReadOnlySpan<byte> bytes)
    {
        fixed (byte* code = bytes)
        {
            ID3D11PixelShader* shader;
            Check(_device->CreatePixelShader(code, (nuint)bytes.Length, null, &shader), "CreatePixelShader");
            return shader;
        }
    }

    private void MakeStates()
    {
        // As D3D11ResidentMarkerPipeline: premultiplied color over the target, scissor on.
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
        Check(_device->CreateBlendState(&blend, &blendState), "CreateBlendState");
        _over = blendState;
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

    private void MakeTimer()
    {
        for (var set = 0; set < Sets; set++)
        {
            _disjoint[set] = (nint)MakeQuery(D3D11_QUERY.D3D11_QUERY_TIMESTAMP_DISJOINT);
            for (var s = 0; s < 3; s++)
            {
                _stamps[(set * 3) + s] = (nint)MakeQuery(D3D11_QUERY.D3D11_QUERY_TIMESTAMP);
            }
        }
    }

    private ID3D11Query* MakeQuery(D3D11_QUERY kind)
    {
        var description = new D3D11_QUERY_DESC { Query = kind };
        ID3D11Query* query;
        Check(_device->CreateQuery(&description, &query), "CreateQuery");
        return query;
    }

    private static void ReleasePages(List<(nint Buffer, nint View, int Count)> pages)
    {
        foreach (var (buffer, view, _) in pages)
        {
            var (b, v) = (buffer, view);
            ReleaseNint(ref v);
            ReleaseNint(ref b);
        }

        pages.Clear();
    }

    // Starts a timed frame on the next set, or returns -1 when that set is still pending (the frame is not timed).
    private int BeginTimer(long frame)
    {
        var set = _nextSet;
        if (frame < 0 || _pending[set])
        {
            return -1;
        }

        _nextSet = (_nextSet + 1) % Sets;
        _setFrame[set] = frame;
        _context->Begin((ID3D11Asynchronous*)_disjoint[set]);
        Stamp(set, 0);
        return set;
    }

    private void Stamp(int set, int index)
    {
        if (set >= 0)
        {
            _context->End((ID3D11Asynchronous*)_stamps[(set * 3) + index]);
        }
    }

    private void EndTimer(int set)
    {
        if (set >= 0)
        {
            _context->End((ID3D11Asynchronous*)_disjoint[set]);
            _pending[set] = true;
        }
    }

    private bool Ready(int set, D3D11_QUERY_DATA_TIMESTAMP_DISJOINT* info, ulong* stamps, uint flags)
    {
        if (_context->GetData((ID3D11Asynchronous*)_disjoint[set], info, (uint)sizeof(D3D11_QUERY_DATA_TIMESTAMP_DISJOINT), flags) != S.S_OK)
        {
            return false;
        }

        for (var s = 0; s < 3; s++)
        {
            if (_context->GetData((ID3D11Asynchronous*)_stamps[(set * 3) + s], stamps + s, sizeof(ulong), flags) != S.S_OK)
            {
                return false;
            }
        }

        return true;
    }
}
