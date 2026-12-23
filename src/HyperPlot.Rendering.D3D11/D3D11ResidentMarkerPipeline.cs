using System.Numerics;
using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace HyperPlot.Rendering.D3D11;

/// <summary>
/// The GPU objects of the resident markers (design §5.1 "常駐の点", §5.5.2, row R3a): the shaders, the states, the constant
/// buffer of a run, the dynamic buffer of the frame's cells, and a structured buffer for each page of points the residency
/// cache keeps. Made with the device and made again after a loss; the pages are sent again from Core then. A run with no
/// highlight is drawn by a pixel shader that reads no depth, a run with one by the shader that multiplies the share the depth
/// carries (design §6.4 "強調のない run の描き方", row R3c2). A run of a polar panel is drawn by its own vertex shader, which
/// reads a table of the directions the pipeline keeps for each (L, Start, σ) (design §5.5.2 "索引の道の polar" "持ち主",
/// row R3e2, Issue #806 Decision 4).
/// </summary>
internal sealed unsafe class D3D11ResidentMarkerPipeline
{
    private readonly D3D11Backend _backend;

    // The tables of the directions of the circles drawn (design §5.5.2 "表" "使い回し"): one an (L, Start, σ), grown to the
    // tables one list draws with; a new circle makes again the table of another that the list has not used, the one used
    // longest ago. The lists drawn are counted (_list), so that a table knows the last list that used it.
    private readonly List<PolarTable> _tables = [];
    private ID3D11VertexShader* _vertexShader;
    private ID3D11VertexShader* _polarVertexShader;

    // The vertex shader the last run bound since Bind: the cartesian one after Bind.
    private ID3D11VertexShader* _boundVertexShader;
    private ID3D11PixelShader* _pixelShader;
    private ID3D11PixelShader* _highlightPixelShader;

    // The shaders of a run whose points have a color and a size of their own (row R3d2), and how its codes are read.
    private ID3D11VertexShader* _encodedVertexShader;
    private ID3D11VertexShader* _encodedPolarVertexShader;
    private ID3D11PixelShader* _encodedPixelShader;
    private ID3D11PixelShader* _encodedHighlightPixelShader;
    private ID3D11Buffer* _codeConstants;

    // The pixel shader the last run bound since Bind, null before the first: another step binds its own between.
    private ID3D11PixelShader* _boundPixelShader;
    private ID3D11BlendState* _overBlend;
    private ID3D11RasterizerState* _rasterizer;
    private ID3D11Buffer* _constants;
    private ID3D11Buffer* _cells;
    private ID3D11ShaderResourceView* _cellView;
    private int _cellCapacity;

    // The turns of the polar cells' angle axes (row R3e2, Issue #806 Decision 9), one a cell of a polar run.
    private ID3D11Buffer* _turns;
    private ID3D11ShaderResourceView* _turnView;
    private int _turnCapacity;

    // The buffer and the view of each slot of the cache's pages, 0 where the slot holds none. Pointers kept as integers:
    // an array cannot hold pointers.
    private nint[] _pages = [];
    private nint[] _pageViews = [];
    private Vector2[] _tableScratch = [];
    private long _list;

    internal D3D11ResidentMarkerPipeline(D3D11Backend backend) => _backend = backend;

    /// <summary>Gets the number of pages that have a buffer. Tests only.</summary>
    internal int PageCount => _pages.Count(p => p != 0);

    /// <summary>Gets the number of tables of the directions of polar circles the pipeline holds (row R3e2). Tests only.</summary>
    internal int PolarTables => _tables.Count;

    /// <summary>Gets the number of times the pipeline computed a table of the directions of a polar circle (row R3e2). Tests only.</summary>
    internal int PolarTablesMade { get; private set; }

    /// <summary>Gets the number of times a run bound its pixel shader. Tests only.</summary>
    internal int PixelShaderBinds { get; private set; }

    /// <summary>
    /// Gets or sets what is called after each run is drawn, with the pixel shader the context held at the draw, read back from
    /// it. Tests only.
    /// </summary>
    internal Action<ResidentPixelShader>? Drew { get; set; }

    internal void Make()
    {
        var device = _backend.Device;
        _vertexShader = MakeVertexShader(Shaders.ResidentMarkerVS);
        _polarVertexShader = MakeVertexShader(Shaders.PolarMarkerVS);
        _encodedVertexShader = MakeVertexShader(Shaders.EncodedMarkerVS);
        _encodedPolarVertexShader = MakeVertexShader(Shaders.EncodedPolarMarkerVS);
        _pixelShader = MakePixelShader(Shaders.ResidentMarkerPS);
        _highlightPixelShader = MakePixelShader(Shaders.ResidentHighlightPS);
        _encodedPixelShader = MakePixelShader(Shaders.EncodedMarkerPS);
        _encodedHighlightPixelShader = MakePixelShader(Shaders.EncodedHighlightPS);

        // Color over the target, premultiplied, as the other markers (design §5.3).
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
            ByteWidth = (uint)sizeof(RunConstants),
            Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
        };
        ID3D11Buffer* buffer;
        _backend.Check(device->CreateBuffer(&constants, null, &buffer), "CreateBuffer");
        _constants = buffer;
        constants.ByteWidth = (uint)sizeof(CodeConstants);
        _backend.Check(device->CreateBuffer(&constants, null, &buffer), "CreateBuffer");
        _codeConstants = buffer;
        (_cellCapacity, _turnCapacity) = (0, 0);
    }

    internal void Release()
    {
        for (var slot = 0; slot < _pages.Length; slot++)
        {
            ReleasePage(slot);
        }

        // A list that draws with a table makes it again (design §5.5.2 "使い回し"), as the pages are sent again.
        foreach (var table in _tables)
        {
            table.Release();
        }

        _tables.Clear();
        Release(ref _cellView);
        Release(ref _cells);
        Release(ref _turnView);
        Release(ref _turns);
        Release(ref _codeConstants);
        Release(ref _constants);
        Release(ref _rasterizer);
        Release(ref _overBlend);
        Release(ref _encodedHighlightPixelShader);
        Release(ref _encodedPixelShader);
        Release(ref _encodedPolarVertexShader);
        Release(ref _encodedVertexShader);
        Release(ref _highlightPixelShader);
        Release(ref _pixelShader);
        Release(ref _polarVertexShader);
        Release(ref _vertexShader);

        // The bound shaders are among those released above: a draw after Make that did not pass Bind would otherwise
        // compare against a freed address, which a new shader may take.
        _boundPixelShader = null;
        _boundVertexShader = null;
        (_cellCapacity, _turnCapacity) = (0, 0);
    }

    /// <summary>
    /// Releases the buffers of the pages the cache let go of and makes a buffer for each page it staged. Called before the
    /// cache is told that the frame's uploads were sent.
    /// </summary>
    internal void UploadPages(PointPages pages)
    {
        foreach (var slot in pages.Dropped)
        {
            if (slot < _pages.Length)
            {
                ReleasePage(slot);
            }
        }

        foreach (ref readonly var upload in pages.Uploads)
        {
            if (upload.Slot >= _pages.Length)
            {
                var length = Math.Max(16, Math.Max(upload.Slot + 1, _pages.Length * 2));
                Array.Resize(ref _pages, length);
                Array.Resize(ref _pageViews, length);
            }

            ReleasePage(upload.Slot);
            if (upload.Codes)
            {
                MakePage(upload.Slot, pages.StagedCodes(upload));
            }
            else
            {
                MakePage(upload.Slot, pages.Staged(upload));
            }
        }
    }

    // Makes the buffer of a page, of its points or of their codes, and the view a run reads it through.
    private void MakePage<T>(int slot, ReadOnlySpan<T> points)
        where T : unmanaged
    {
        var description = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)(points.Length * sizeof(T)),
            Usage = D3D11_USAGE.D3D11_USAGE_IMMUTABLE,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
            MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_BUFFER_STRUCTURED,
            StructureByteStride = (uint)sizeof(T),
        };
        ID3D11Buffer* buffer;

        // The span bounds the bytes the device copies: ByteWidth is its length.
        fixed (T* data = points)
        {
            var initial = new D3D11_SUBRESOURCE_DATA { pSysMem = data };
            _backend.Check(_backend.Device->CreateBuffer(&description, &initial, &buffer), "CreateBuffer");
        }

        var view = new D3D11_SHADER_RESOURCE_VIEW_DESC
        {
            Format = DXGI_FORMAT.DXGI_FORMAT_UNKNOWN,
            ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_BUFFER,
        };
        view.Buffer.FirstElement = 0;
        view.Buffer.NumElements = (uint)points.Length;
        ID3D11ShaderResourceView* resourceView;
        var result = _backend.Device->CreateShaderResourceView((ID3D11Resource*)buffer, &view, &resourceView);
        if (result.FAILED)
        {
            // The buffer has no owner yet.
            _ = buffer->Release();
        }

        _backend.Check(result, "CreateShaderResourceView");
        _pages[slot] = (nint)buffer;
        _pageViews[slot] = (nint)resourceView;
    }

    /// <summary>
    /// Sends the frame's cells' records and its polar cells' turns (row R3e2), growing each buffer to twice its size when they
    /// do not fit.
    /// </summary>
    internal void Upload(ReadOnlySpan<ResidentCellRecord> cells, ReadOnlySpan<ResidentCellTurn> turns)
    {
        // A list begins: the tables it draws with from now on are not the ones a new circle takes.
        _list++;
        Send(cells, ref _cells, ref _cellView, ref _cellCapacity);
        Send(turns, ref _turns, ref _turnView, ref _turnCapacity);
    }

    // Sends the frame's structures into a dynamic structured buffer, made again at twice its capacity when they do not fit.
    private void Send<T>(ReadOnlySpan<T> items, ref ID3D11Buffer* buffer, ref ID3D11ShaderResourceView* view, ref int capacity)
        where T : unmanaged
    {
        if (items.IsEmpty)
        {
            return;
        }

        if (items.Length > capacity)
        {
            Release(ref view);
            Release(ref buffer);
            var grown = Math.Max(items.Length, Math.Max(64, capacity * 2));
            var description = new D3D11_BUFFER_DESC
            {
                ByteWidth = (uint)(grown * sizeof(T)),
                Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
                CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
                MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_BUFFER_STRUCTURED,
                StructureByteStride = (uint)sizeof(T),
            };
            ID3D11Buffer* made;
            _backend.Check(_backend.Device->CreateBuffer(&description, null, &made), "CreateBuffer");
            buffer = made;
            var viewDescription = new D3D11_SHADER_RESOURCE_VIEW_DESC
            {
                Format = DXGI_FORMAT.DXGI_FORMAT_UNKNOWN,
                ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_BUFFER,
            };
            viewDescription.Buffer.FirstElement = 0;
            viewDescription.Buffer.NumElements = (uint)grown;
            ID3D11ShaderResourceView* resourceView;
            _backend.Check(
                _backend.Device->CreateShaderResourceView((ID3D11Resource*)made, &viewDescription, &resourceView),
                "CreateShaderResourceView"
            );
            view = resourceView;
            capacity = grown;
        }

        // The mapped memory holds capacity structures; the span bounds the copy to the ones there are.
        D3D11_MAPPED_SUBRESOURCE mapped;
        _backend.Check(_backend.Context->Map((ID3D11Resource*)buffer, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped), "Map");
        items.CopyTo(new Span<T>(mapped.pData, capacity));
        _backend.Context->Unmap((ID3D11Resource*)buffer, 0);
    }

    /// <summary>
    /// Sets what every run shares: after a step of another kind, which binds its own. The pixel shader is left to the runs.
    /// </summary>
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
        context->VSSetConstantBuffers(1, 1, &constants);

        // The pixel shader reads the run's look from the same constants.
        context->PSSetConstantBuffers(1, 1, &constants);

        // Where a run finds its points' colors and sizes, and the table the colors are in (row R3d2).
        var codeConstants = _codeConstants;
        context->VSSetConstantBuffers(2, 1, &codeConstants);
        var colorTables = _backend.ColorTables;
        context->VSSetShaderResources(8, 1, &colorTables);
        var cellView = _cellView;
        context->VSSetShaderResources(2, 1, &cellView);
        var turnView = _turnView;
        context->VSSetShaderResources(6, 1, &turnView);

        // The regions of the list's selections, which the vertex shader judges each center by (row R3c).
        var regions = _backend.Highlights.Regions;
        context->VSSetShaderResources(3, 1, &regions);
        var masks = _backend.Highlights.Masks;
        context->VSSetShaderResources(4, 1, &masks);
        context->VSSetShader(_vertexShader, null, 0);
        _boundVertexShader = _vertexShader;
        _boundPixelShader = null;
        context->OMSetBlendState(_overBlend, null, 0xFFFFFFFF);
        var view = target.View;
        context->OMSetRenderTargets(1, &view, null);
    }

    /// <summary>
    /// Draws one run: the points of one page from the run's first, under one clip, in one call. A run whose page has no
    /// buffer draws nothing. The run binds the pixel shader of its highlight when the run before took the other one.
    /// </summary>
    internal void Draw(D3D11RenderTarget target, in ResidentMarkerRun run)
    {
        if (!HoldsPage(run.Slot) || run.Count <= 0 || (run.Codes.Drawn && !HoldsPage(run.Codes.Slot)))
        {
            return;
        }

        var width = target.Description.Width;
        var height = target.Description.Height;
        var scissor = new RECT(
            (int)Math.Clamp(run.Clip.Left, 0, width),
            (int)Math.Clamp(run.Clip.Top, 0, height),
            (int)Math.Clamp(run.Clip.Right, 0, width),
            (int)Math.Clamp(run.Clip.Bottom, 0, height)
        );
        var context = _backend.Context;

        // The runs of a panel share their highlight, so a list switches at most once a panel (design §6.4).
        var encoded = run.Codes.Drawn;
        var pixelShader =
            run.Highlight == 0 ? (encoded ? _encodedPixelShader : _pixelShader)
            : encoded ? _encodedHighlightPixelShader
            : _highlightPixelShader;
        if (pixelShader != _boundPixelShader)
        {
            context->PSSetShader(pixelShader, null, 0);
            _boundPixelShader = pixelShader;
            PixelShaderBinds++;
        }

        // A polar run maps its centers on its circle, through the table of its (L, Start, σ).
        var polar = run.Polar.Length > 0;
        var vertexShader = VertexShaderOf(polar, encoded);
        if (vertexShader != _boundVertexShader)
        {
            context->VSSetShader(vertexShader, null, 0);
            _boundVertexShader = vertexShader;
        }

        if (polar)
        {
            var tableView = TableOf(run.Polar);
            context->VSSetShaderResources(5, 1, &tableView);
        }

        context->RSSetScissorRects(1, &scissor);
        var pageView = (ID3D11ShaderResourceView*)_pageViews[run.Slot];
        context->VSSetShaderResources(1, 1, &pageView);
        D3D11_MAPPED_SUBRESOURCE mapped;
        if (encoded)
        {
            var codes = run.Codes;
            var codeView = (ID3D11ShaderResourceView*)_pageViews[codes.Slot];
            context->VSSetShaderResources(7, 1, &codeView);
            _backend.Check(context->Map((ID3D11Resource*)_codeConstants, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped), "Map");
            *(CodeConstants*)mapped.pData = new CodeConstants
            {
                First = (uint)codes.First,
                Table = codes.Table,
                Reverse = codes.Reverse ? 1u : 0u,
                Opacity = codes.Opacity,
                Least = codes.Least,
                Step = (codes.Greatest - codes.Least) / (PointCode.GreatestSize - 1),
            };
            context->Unmap((ID3D11Resource*)_codeConstants, 0);
        }

        var values = new RunConstants
        {
            InverseSize = new Vector2(1f / width, 1f / height),
            Cells = (uint)run.Cells,
            Highlight = (uint)run.Highlight,
            Size = run.Size,
            Kind = run.Kind,
            Swap = run.Swap ? 1u : 0u,
            First = (uint)run.First,
            Color = run.Color,
            ClampLow = run.ClampLow,
            ClampHigh = run.ClampHigh,
        };
        if (polar)
        {
            var circle = run.Polar;
            values.PolarCenter = new Vector2((float)circle.CenterX, (float)circle.CenterY);
            values.PolarInner = circle.Inner;
            values.PolarOuter = (float)circle.Outer;
            values.PolarSigma = circle.Clockwise ? 1 : -1;
            values.PolarTurn = (float)(2 * Math.PI / circle.Length);
            values.PolarInverseLength = (float)(1.0 / circle.Length);
            values.PolarLength = (uint)circle.Length;
            values.PolarThetaIsY = circle.ThetaIsY ? 1u : 0u;
            values.PolarTurns = (uint)circle.Turns;
        }

        _backend.Check(context->Map((ID3D11Resource*)_constants, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped), "Map");
        *(RunConstants*)mapped.pData = values;
        context->Unmap((ID3D11Resource*)_constants, 0);
        context->DrawInstanced(4, (uint)run.Count, 0, 0);
        if (Drew is { } drew)
        {
            drew(BoundPixelShader());
        }
    }

    /// <summary>
    /// Returns the centers the vertex shader of a run of the last list makes, a point after another in the run's order (NaN
    /// for a point it does not draw), and the run's points as its page holds them: x, y, and the cell. Read through a stream
    /// output, with nothing rasterized (design §10 row R3e2). Tests and measurements only.
    /// </summary>
    internal (Vector2[] Centers, ResidentPointBits[] Points) Capture(D3D11RenderTarget target, in ResidentMarkerRun run)
    {
        var device = _backend.Device;
        var context = _backend.Context;
        var polar = run.Polar.Length > 0;
        ID3D11GeometryShader* stream = null;
        ID3D11Buffer* output = null;
        ID3D11Buffer* staging = null;
        ID3D11Buffer* pointStaging = null;
        try
        {
            // A geometry shader made from a vertex shader's bytecode streams that shader's outputs: here its CENTER.
            var code =
                run.Codes.Drawn ? (polar ? Shaders.EncodedPolarMarkerVS : Shaders.EncodedMarkerVS)
                : polar ? Shaders.PolarMarkerVS
                : Shaders.ResidentMarkerVS;
            var name = "CENTER\0"u8;
            uint stride = (uint)sizeof(Vector2);
            fixed (byte* semantic = name)
            {
                fixed (byte* bytes = code)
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
                    var noRasterizedStream = TerraFX.Interop.DirectX.D3D11.D3D11_SO_NO_RASTERIZED_STREAM;
                    _backend.Check(
                        device->CreateGeometryShaderWithStreamOutput(
                            bytes,
                            (nuint)code.Length,
                            &entry,
                            1,
                            &stride,
                            1,
                            noRasterizedStream,
                            null,
                            &stream
                        ),
                        "CreateGeometryShaderWithStreamOutput"
                    );
                }
            }

            // Each instance makes its four corners, all with the point's center.
            var vertices = run.Count * 4;
            var description = new D3D11_BUFFER_DESC
            {
                ByteWidth = (uint)(vertices * sizeof(Vector2)),
                Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_STREAM_OUTPUT,
            };
            _backend.Check(device->CreateBuffer(&description, null, &output), "CreateBuffer");
            description.Usage = D3D11_USAGE.D3D11_USAGE_STAGING;
            description.BindFlags = 0;
            description.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
            _backend.Check(device->CreateBuffer(&description, null, &staging), "CreateBuffer");

            Bind(target);
            context->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D11_PRIMITIVE_TOPOLOGY_POINTLIST);
            context->GSSetShader(stream, null, 0);
            uint offset = 0;
            context->SOSetTargets(1, &output, &offset);
            Draw(target, run);
            ID3D11Buffer* none = null;
            context->SOSetTargets(1, &none, &offset);
            context->GSSetShader(null, null, 0);
            Unbind();
            context->CopyResource((ID3D11Resource*)staging, (ID3D11Resource*)output);
            D3D11_MAPPED_SUBRESOURCE mapped;
            _backend.Check(context->Map((ID3D11Resource*)staging, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped), "Map");
            var centers = new Vector2[run.Count];
            var read = new ReadOnlySpan<Vector2>(mapped.pData, vertices);
            for (var i = 0; i < centers.Length; i++)
            {
                centers[i] = read[i * 4];
            }

            context->Unmap((ID3D11Resource*)staging, 0);

            // The run's points, out of its page's buffer.
            var pointBytes = (uint)(run.Count * sizeof(ResidentPointBits));
            description.ByteWidth = pointBytes;
            _backend.Check(device->CreateBuffer(&description, null, &pointStaging), "CreateBuffer");
            var box = new D3D11_BOX
            {
                left = (uint)(run.First * sizeof(ResidentPointBits)),
                right = (uint)(run.First * sizeof(ResidentPointBits)) + pointBytes,
                top = 0,
                bottom = 1,
                front = 0,
                back = 1,
            };
            context->CopySubresourceRegion((ID3D11Resource*)pointStaging, 0, 0, 0, 0, (ID3D11Resource*)_pages[run.Slot], 0, &box);
            _backend.Check(context->Map((ID3D11Resource*)pointStaging, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped), "Map");
            var points = new ReadOnlySpan<ResidentPointBits>(mapped.pData, run.Count).ToArray();
            context->Unmap((ID3D11Resource*)pointStaging, 0);
            return (centers, points);
        }
        finally
        {
            Release(ref pointStaging);
            Release(ref staging);
            Release(ref output);
            Release(ref stream);
        }
    }

    /// <summary>Leaves nothing bound, so that a readback or a clear finds the target free.</summary>
    internal void Unbind()
    {
        var context = _backend.Context;
        ID3D11ShaderResourceView* noView = null;
        context->VSSetShaderResources(1, 1, &noView);
        context->VSSetShaderResources(2, 1, &noView);
        context->VSSetShaderResources(3, 1, &noView);
        context->VSSetShaderResources(4, 1, &noView);
        context->VSSetShaderResources(5, 1, &noView);
        context->VSSetShaderResources(6, 1, &noView);
        context->VSSetShaderResources(7, 1, &noView);
        context->VSSetShaderResources(8, 1, &noView);
        context->OMSetRenderTargets(0, null, null);
    }

    private bool HoldsPage(int slot) => (uint)slot < (uint)_pageViews.Length && _pageViews[slot] != 0;

    private ID3D11VertexShader* VertexShaderOf(bool polar, bool encoded) =>
        encoded ? (polar ? _encodedPolarVertexShader : _encodedVertexShader)
        : polar ? _polarVertexShader
        : _vertexShader;

    private ID3D11VertexShader* MakeVertexShader(ReadOnlySpan<byte> bytes)
    {
        fixed (byte* code = bytes)
        {
            ID3D11VertexShader* shader;
            _backend.Check(_backend.Device->CreateVertexShader(code, (nuint)bytes.Length, null, &shader), "CreateVertexShader");
            return shader;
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

    // The pixel shader the context holds, as a test reads it: not the one this pipeline means to have bound.
    private ResidentPixelShader BoundPixelShader()
    {
        ID3D11PixelShader* bound;
        uint instances = 0;
        _backend.Context->PSGetShader(&bound, null, &instances);
        var kind =
            bound == _pixelShader ? ResidentPixelShader.Plain
            : bound == _highlightPixelShader ? ResidentPixelShader.Highlight
            : bound == _encodedPixelShader ? ResidentPixelShader.Encoded
            : bound == _encodedHighlightPixelShader ? ResidentPixelShader.EncodedHighlight
            : ResidentPixelShader.Other;
        if (bound != null)
        {
            _ = bound->Release();
        }

        return kind;
    }

    /// <summary>
    /// Returns the view of the table of a circle's (L, Start, σ) (design §5.5.2 "表" "使い回し"): the one the pipeline holds,
    /// or one made now in the place of the table that the list has not drawn with and that was used longest ago, or a new
    /// one when the list draws with them all. A list that draws the circles of the list before makes no table and allocates
    /// nothing.
    /// </summary>
    private ID3D11ShaderResourceView* TableOf(in ResidentPolar circle)
    {
        PolarTable? free = null;
        foreach (var table in _tables)
        {
            if (table.Length == circle.Length && table.Start.Equals(circle.Start) && table.Clockwise == circle.Clockwise)
            {
                table.Used = _list;
                return (ID3D11ShaderResourceView*)table.View;
            }

            if (table.Used != _list && (free is null || table.Used < free.Used))
            {
                free = table;
            }
        }

        if (free is null)
        {
            free = new PolarTable();
            _tables.Add(free);
        }

        free.Release();
        (free.Length, free.Start, free.Clockwise, free.Used) = (circle.Length, circle.Start, circle.Clockwise, _list);
        if (_tableScratch.Length < circle.Length)
        {
            _tableScratch = new Vector2[circle.Length];
        }

        var entries = _tableScratch.AsSpan(0, circle.Length);
        ResidentPolar.Table(circle.Length, circle.Start, circle.Clockwise, entries);
        PolarTablesMade++;
        var description = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)(entries.Length * sizeof(Vector2)),
            Usage = D3D11_USAGE.D3D11_USAGE_IMMUTABLE,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
            MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_BUFFER_STRUCTURED,
            StructureByteStride = (uint)sizeof(Vector2),
        };
        ID3D11Buffer* buffer;

        // The span bounds the bytes the device copies: ByteWidth is its length.
        fixed (Vector2* data = entries)
        {
            var initial = new D3D11_SUBRESOURCE_DATA { pSysMem = data };
            _backend.Check(_backend.Device->CreateBuffer(&description, &initial, &buffer), "CreateBuffer");
        }

        var view = new D3D11_SHADER_RESOURCE_VIEW_DESC
        {
            Format = DXGI_FORMAT.DXGI_FORMAT_UNKNOWN,
            ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_BUFFER,
        };
        view.Buffer.FirstElement = 0;
        view.Buffer.NumElements = (uint)entries.Length;
        ID3D11ShaderResourceView* resourceView;
        var result = _backend.Device->CreateShaderResourceView((ID3D11Resource*)buffer, &view, &resourceView);
        if (result.FAILED)
        {
            // The buffer has no owner yet.
            _ = buffer->Release();
        }

        _backend.Check(result, "CreateShaderResourceView");
        (free.Buffer, free.View) = ((nint)buffer, (nint)resourceView);
        return resourceView;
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

    private void ReleasePage(int slot)
    {
        if (_pageViews[slot] != 0)
        {
            _ = ((IUnknown*)_pageViews[slot])->Release();
            _pageViews[slot] = 0;
        }

        if (_pages[slot] != 0)
        {
            _ = ((IUnknown*)_pages[slot])->Release();
            _pages[slot] = 0;
        }
    }

    /// <summary>The <c>ResidentMarkers</c> constant buffer of Markers.hlsl, 112 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct RunConstants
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
        public Vector2 PolarCenter;
        public float PolarInner;
        public float PolarOuter;
        public float PolarSigma;
        public float PolarTurn;
        public float PolarInverseLength;
        public uint PolarLength;
        public uint PolarThetaIsY;
        public uint PolarTurns;

        // The rest of the last 16 bytes, which a constant buffer's size is a multiple of.
        public Vector2 Padding;
    }

    /// <summary>The <c>ResidentCodes</c> constant buffer of Markers.hlsl, 32 bytes (row R3d2).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct CodeConstants
    {
        public uint First;
        public int Table;
        public uint Reverse;
        public float Opacity;
        public float Least;
        public float Step;
        public Vector2 Unused;
    }

    /// <summary>A table of the directions of a polar circle on the GPU, and the circle it is of (row R3e2).</summary>
    private sealed class PolarTable
    {
        public int Length;
        public double Start;
        public bool Clockwise;

        // The number of the last list that drew with the table.
        public long Used;

        // The buffer and its view, kept as integers as the pages' are.
        public nint Buffer;
        public nint View;

        public void Release()
        {
            if (View != 0)
            {
                _ = ((IUnknown*)View)->Release();
                View = 0;
            }

            if (Buffer != 0)
            {
                _ = ((IUnknown*)Buffer)->Release();
                Buffer = 0;
            }
        }
    }
}

/// <summary>The pixel shader a resident run was drawn with, as a test reads it (row R3c2).</summary>
internal enum ResidentPixelShader
{
    /// <summary>Neither of the resident markers' shaders.</summary>
    Other,

    /// <summary>The shader of a run with no highlight, which reads no depth.</summary>
    Plain,

    /// <summary>The shader of a run with a highlight, which multiplies the share the depth carries.</summary>
    Highlight,

    /// <summary>The shader of a run whose points have a color and a size of their own, with no highlight (row R3d2).</summary>
    Encoded,

    /// <summary>The shader of such a run with a highlight.</summary>
    EncodedHighlight,
}

/// <summary>A resident point as a page holds it: x and y in units of 2^-32 of its cell's extent, and its cell in the run's cells.</summary>
internal readonly record struct ResidentPointBits(uint X, uint Y, uint Cell);
