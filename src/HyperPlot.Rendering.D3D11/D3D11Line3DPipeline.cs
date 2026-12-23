using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace HyperPlot.Rendering.D3D11;

/// <summary>
/// The GPU objects of the polylines in three dimensions (design §5.3 "深度", ADR 0004, row K1b): the shaders of Lines3D.hlsl
/// beside the color and zero passes of the two-dimensional lines, the constant buffer, and the records of the projected
/// segments and pieces. Made with the device and made again after a loss.
/// </summary>
internal sealed unsafe class D3D11Line3DPipeline(D3D11Backend backend, D3D11DepthStates states)
{
    private readonly D3D11RecordBuffer<Segment3DRecord> _segments = new(backend);
    private readonly D3D11RecordBuffer<Piece3DRecord> _pieces = new(backend);
    private ID3D11VertexShader* _segmentVs;
    private ID3D11VertexShader* _pieceVs;
    private ID3D11VertexShader* _boundsVs;
    private ID3D11PixelShader* _coveragePs;
    private ID3D11PixelShader* _coverageDepthPs;
    private ID3D11PixelShader* _roundDepthPs;
    private ID3D11PixelShader* _colorPs;
    private ID3D11PixelShader* _zeroPs;
    private ID3D11PixelShader* _segmentMaskPs;
    private ID3D11PixelShader* _segmentMaskDepthPs;
    private ID3D11PixelShader* _segmentDepthPs;
    private ID3D11PixelShader* _pieceMaskPs;
    private ID3D11PixelShader* _pieceMaskDepthPs;
    private ID3D11PixelShader* _pieceDepthPs;
    private ID3D11PixelShader* _maskColorPs;
    private ID3D11PixelShader* _maskZeroPs;
    private ID3D11BlendState* _maxBlend;
    private ID3D11BlendState* _writeBlend;
    private ID3D11Buffer* _constants;

    /// <summary>Gets the capacity of the segment buffer, for the tests of its growth.</summary>
    internal int SegmentCapacity => _segments.Capacity;

    /// <summary>
    /// Gets or sets a hook of the measurements, called around the passes of a solid polyline: with 0 before the coverage, and
    /// with 1 to 4 after the coverage, the color, the zero, and the depth. The frame does not set it.
    /// </summary>
    internal Action<int>? TestPassed { get; set; }

    internal void Make()
    {
        _segmentVs = states.MakeVertexShader(Shaders.Segment3DVS);
        _pieceVs = states.MakeVertexShader(Shaders.Piece3DVS);
        _boundsVs = states.MakeVertexShader(Shaders.BoundsVS);
        _coveragePs = states.MakePixelShader(Shaders.Coverage3DPS);
        _coverageDepthPs = states.MakePixelShader(Shaders.CoverageDepth3DPS);
        _roundDepthPs = states.MakePixelShader(Shaders.RoundDepth3DPS);
        _colorPs = states.MakePixelShader(Shaders.ColorPS);
        _zeroPs = states.MakePixelShader(Shaders.ZeroPS);
        _segmentMaskPs = states.MakePixelShader(Shaders.SegmentMask3DPS);
        _segmentMaskDepthPs = states.MakePixelShader(Shaders.SegmentMaskDepth3DPS);
        _segmentDepthPs = states.MakePixelShader(Shaders.SegmentDepth3DPS);
        _pieceMaskPs = states.MakePixelShader(Shaders.PieceMask3DPS);
        _pieceMaskDepthPs = states.MakePixelShader(Shaders.PieceMaskDepth3DPS);
        _pieceDepthPs = states.MakePixelShader(Shaders.PieceDepth3DPS);
        _maskColorPs = states.MakePixelShader(Shaders.MaskColorPS);
        _maskZeroPs = states.MakePixelShader(Shaders.MaskZeroPS);
        _maxBlend = states.MakeBlend(D3D11_BLEND.D3D11_BLEND_ONE, D3D11_BLEND_OP.D3D11_BLEND_OP_MAX, enable: true);
        _writeBlend = states.MakeBlend(D3D11_BLEND.D3D11_BLEND_ZERO, D3D11_BLEND_OP.D3D11_BLEND_OP_ADD, enable: false);
        _constants = states.MakeConstants(sizeof(Constants));
    }

    internal void Release()
    {
        _pieces.Release();
        _segments.Release();
        D3D11DepthStates.Release(ref _constants);
        D3D11DepthStates.Release(ref _writeBlend);
        D3D11DepthStates.Release(ref _maxBlend);
        D3D11DepthStates.Release(ref _maskZeroPs);
        D3D11DepthStates.Release(ref _maskColorPs);
        D3D11DepthStates.Release(ref _pieceDepthPs);
        D3D11DepthStates.Release(ref _pieceMaskDepthPs);
        D3D11DepthStates.Release(ref _pieceMaskPs);
        D3D11DepthStates.Release(ref _segmentDepthPs);
        D3D11DepthStates.Release(ref _segmentMaskDepthPs);
        D3D11DepthStates.Release(ref _segmentMaskPs);
        D3D11DepthStates.Release(ref _zeroPs);
        D3D11DepthStates.Release(ref _colorPs);
        D3D11DepthStates.Release(ref _roundDepthPs);
        D3D11DepthStates.Release(ref _coverageDepthPs);
        D3D11DepthStates.Release(ref _coveragePs);
        D3D11DepthStates.Release(ref _boundsVs);
        D3D11DepthStates.Release(ref _pieceVs);
        D3D11DepthStates.Release(ref _segmentVs);
    }

    /// <summary>Sends the list's segments and pieces.</summary>
    internal void Upload(RenderList list)
    {
        _segments.Upload(list.Segments3D);
        _pieces.Upload(list.Pieces3D);
    }

    /// <summary>Sets what every polyline shares: after a step of another kind, which binds its own.</summary>
    internal void Bind(D3D11RenderTarget target)
    {
        states.BindQuads(target);
        var context = backend.Context;
        var constants = _constants;
        context->VSSetConstantBuffers(0, 1, &constants);
        context->PSSetConstantBuffers(0, 1, &constants);
        var segments = _segments.View;
        context->VSSetShaderResources(0, 1, &segments);
        var pieces = _pieces.View;
        context->VSSetShaderResources(1, 1, &pieces);
    }

    /// <summary>
    /// Draws one polyline: the three passes of a two-dimensional one with the first tested against the depth, then its own
    /// depth when it writes (design §5.3 "深度").
    /// </summary>
    internal void Draw(D3D11RenderTarget target, in Polyline3DRecord polyline)
    {
        var context = backend.Context;
        var line = polyline.Line;
        var width = target.Description.Width;
        var height = target.Description.Height;
        var clipLeft = (int)Math.Clamp(line.Clip.Left, 0, width);
        var clipTop = (int)Math.Clamp(line.Clip.Top, 0, height);
        var clipRight = (int)Math.Clamp(line.Clip.Right, 0, width);
        var clipBottom = (int)Math.Clamp(line.Clip.Bottom, 0, height);

        // Where pass 1 can write, as D3D11LinePipeline.Draw: a miter reaches MiterLimit half widths past its point, a square √2.
        var masked = RenderList.UsesPieces(line.Style);
        var spread =
            !masked ? 1
            : line.Style.Join == LineJoin.Miter ? MathF.Max(line.Style.MiterLimit, 1.4143f)
            : 1.4143f;
        var reach = (line.Style.Width * 0.5f * spread) + 1;
        var left = MathF.Max(line.MinX - reach, clipLeft);
        var top = MathF.Max(line.MinY - reach, clipTop);
        var right = MathF.Min(line.MaxX + reach, clipRight);
        var bottom = MathF.Min(line.MaxY + reach, clipBottom);
        if (left >= right || top >= bottom)
        {
            return;
        }

        WriteConstants(line, width, height, left, top, right, bottom);
        var scissor = new RECT(clipLeft, clipTop, clipRight, clipBottom);
        context->RSSetScissorRects(1, &scissor);
        var tests = polyline.Depth != DepthMode.None;
        if (masked)
        {
            DrawMasked(target, line, tests);
        }
        else
        {
            DrawRound(target, line, tests);
        }

        if (polyline.Depth == DepthMode.TestWrite)
        {
            // 4. The depth where a segment or a piece alone covers half of the pixel, for what is drawn later.
            context->OMSetRenderTargets(0, null, target.DepthView);
            context->OMSetDepthStencilState(states.WriteLessEqual, 0);
            DrawSegments(line, masked ? _segmentDepthPs : _roundDepthPs);
            DrawPieces(line, _pieceDepthPs);
            context->OMSetDepthStencilState(states.None, 0);
            TestPassed?.Invoke(4);
        }
    }

    /// <summary>Leaves nothing bound, and the depth state the two-dimensional commands draw with.</summary>
    internal void Unbind()
    {
        var context = backend.Context;
        var none = stackalloc ID3D11ShaderResourceView*[2];
        none[0] = null;
        none[1] = null;
        context->OMSetRenderTargets(0, null, null);
        context->VSSetShaderResources(0, 2, none);
        context->OMSetDepthStencilState(states.None, 0);
    }

    private void DrawRound(D3D11RenderTarget target, in PolylineRecord line, bool tests)
    {
        var context = backend.Context;
        ID3D11ShaderResourceView* noView = null;
        var coverageTarget = target.CoverageView;
        var coverageView = target.CoverageResourceView;
        var colorTarget = target.View;

        // 1. The coverage of every segment that nothing nearer hides.
        TestPassed?.Invoke(0);
        context->OMSetRenderTargets(1, &coverageTarget, tests ? target.DepthView : null);
        context->OMSetDepthStencilState(tests ? states.TestLessEqual : states.None, 0);
        context->OMSetBlendState(_maxBlend, null, 0xFFFFFFFF);
        DrawSegments(line, tests ? _coverageDepthPs : _coveragePs);
        TestPassed?.Invoke(1);

        // 2. The color once, over the target. A texture leaves the output before it is read, and the reverse.
        context->OMSetRenderTargets(1, &colorTarget, null);
        context->OMSetDepthStencilState(states.None, 0);
        context->OMSetBlendState(states.Over, null, 0xFFFFFFFF);
        context->VSSetShader(_boundsVs, null, 0);
        context->PSSetShader(_colorPs, null, 0);
        context->PSSetShaderResources(0, 1, &coverageView);
        context->Draw(4, 0);
        TestPassed?.Invoke(2);

        // 3. Zero back over the same box, for the next polyline.
        context->PSSetShaderResources(0, 1, &noView);
        context->OMSetRenderTargets(1, &coverageTarget, null);
        context->OMSetBlendState(_writeBlend, null, 0xFFFFFFFF);
        context->PSSetShader(_zeroPs, null, 0);
        context->Draw(4, 0);
        TestPassed?.Invoke(3);
    }

    private void DrawMasked(D3D11RenderTarget target, in PolylineRecord line, bool tests)
    {
        var context = backend.Context;
        ID3D11ShaderResourceView* noView = null;
        var colorTarget = target.View;
        var mask = target.MaskAccess;
        var maskView = target.MaskResourceView;

        // 1. The samples of every segment and piece that nothing nearer hides. The shader tests the depth: an unordered
        // view keeps what a fragment wrote even when the depth test after the shader refuses the fragment.
        context->OMSetRenderTargetsAndUnorderedAccessViews(0, null, null, 0, 1, &mask, null);
        if (tests)
        {
            var depth = target.DepthResourceView;
            context->PSSetShaderResources(2, 1, &depth);
        }

        DrawSegments(line, tests ? _segmentMaskDepthPs : _segmentMaskPs);
        DrawPieces(line, tests ? _pieceMaskDepthPs : _pieceMaskPs);

        // 2. The color once, over the target; the mask and the depth leave first.
        context->PSSetShaderResources(2, 1, &noView);
        context->OMSetRenderTargets(1, &colorTarget, null);
        context->OMSetBlendState(states.Over, null, 0xFFFFFFFF);
        context->VSSetShader(_boundsVs, null, 0);
        context->PSSetShader(_maskColorPs, null, 0);
        context->PSSetShaderResources(0, 1, &maskView);
        context->Draw(4, 0);

        // 3. 0 back over the same box, for the next polyline.
        context->PSSetShaderResources(0, 1, &noView);
        context->OMSetRenderTargetsAndUnorderedAccessViews(0, null, null, 0, 1, &mask, null);
        context->PSSetShader(_maskZeroPs, null, 0);
        context->Draw(4, 0);
    }

    private void DrawSegments(in PolylineRecord line, ID3D11PixelShader* shader)
    {
        var context = backend.Context;
        context->VSSetShader(_segmentVs, null, 0);
        context->PSSetShader(shader, null, 0);
        context->DrawInstanced(4, (uint)line.SegmentCount, 0, 0);
    }

    private void DrawPieces(in PolylineRecord line, ID3D11PixelShader* shader)
    {
        if (line.PieceCount == 0)
        {
            return;
        }

        var context = backend.Context;
        context->VSSetShader(_pieceVs, null, 0);
        context->PSSetShader(shader, null, 0);
        context->DrawInstanced(4, (uint)line.PieceCount, 0, 0);
    }

    private void WriteConstants(in PolylineRecord line, int width, int height, float left, float top, float right, float bottom)
    {
        var style = line.Style;
        var dash = style.Dash.GetValueOrDefault();
        var values = new Constants
        {
            InverseWidth = 1f / width,
            InverseHeight = 1f / height,
            SegmentStart = (uint)line.SegmentStart,
            HalfWidth = style.Width * 0.5f,
            PieceStart = (uint)line.PieceStart,
            Cap = (uint)style.Cap,
            DashOffset = dash.Offset,
            IntervalCount = (uint)dash.Count,
            Color = RenderList.Premultiply(style.Color),
            Left = left,
            Top = top,
            Right = right,
            Bottom = bottom,
        };
        var sum = 0f;
        for (var i = 0; i < dash.Count; i++)
        {
            sum += dash[i];
            values.Ends[i] = sum;
        }

        D3D11_MAPPED_SUBRESOURCE mapped;
        backend.Check(backend.Context->Map((ID3D11Resource*)_constants, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped), "Map");
        *(Constants*)mapped.pData = values;
        backend.Context->Unmap((ID3D11Resource*)_constants, 0);
    }

    [InlineArray(LineDash.MaxIntervals)]
    private struct DashEnds
    {
        private float _element;
    }

    /// <summary>The <c>Line</c> constant buffer of LineMask.hlsl, 112 bytes; the last 16, a polar panel's, stay 0.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Constants
    {
        public float InverseWidth;
        public float InverseHeight;
        public uint SegmentStart;
        public float HalfWidth;
        public uint PieceStart;
        public uint Cap;
        public float DashOffset;
        public uint IntervalCount;
        public System.Numerics.Vector4 Color;
        public float Left;
        public float Top;
        public float Right;
        public float Bottom;
        public DashEnds Ends;
        public System.Numerics.Vector4 Polar;
    }
}
