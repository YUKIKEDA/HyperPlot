using System.Numerics;
using TerraFX.Interop.DirectX;

namespace HyperPlot.Rendering.D3D11;

/// <summary>Spike #517 (row R3d2), throwaway: the resident markers with 4 bytes a point beside each page.</summary>
internal sealed unsafe partial class D3D11ResidentMarkerPipeline
{
    private readonly nint[] _encodedVertex = new nint[5];
    private readonly nint[] _encodedPixel = new nint[5];
    private readonly Dictionary<int, ResidentPointBits[]> _keptPoints = [];
    private readonly Dictionary<int, nint> _encodedViews = [];
    private nint _colorView;

    /// <summary>Makes the 4 bytes of a page's points, in the page's order. Null keeps no points.</summary>
    internal delegate void Encode(int slot, ReadOnlySpan<ResidentPointBits> points, Span<uint> looks);

    /// <summary>Gets or sets the form the runs are drawn with.</summary>
    internal EncodedMarkers EncodedForm { get; set; }

    /// <summary>Gets or sets the least diameter and the pixels of one size code.</summary>
    internal Vector2 EncodedSize { get; set; }

    /// <summary>Gets or sets a value indicating whether the pages' points are kept to encode them.</summary>
    internal bool KeepsPoints { get; set; }

    /// <summary>Encodes every page on the GPU again.</summary>
    internal void EncodeAll(Encode encode)
    {
        foreach (var (slot, points) in _keptPoints)
        {
            if (_encodedViews.Remove(slot, out var old))
            {
                _ = ((ID3D11ShaderResourceView*)old)->Release();
            }

            var looks = new uint[points.Length];
            encode(slot, points, looks);
            fixed (uint* data = looks)
            {
                _encodedViews[slot] = MakeBuffer(data, sizeof(uint), looks.Length);
            }
        }
    }

    /// <summary>Sets the 256 premultiplied colors.</summary>
    internal void SetEncodedColors(ReadOnlySpan<Vector4> colors)
    {
        if (_colorView != 0)
        {
            _ = ((ID3D11ShaderResourceView*)_colorView)->Release();
        }

        fixed (Vector4* data = colors)
        {
            _colorView = MakeBuffer(data, sizeof(Vector4), colors.Length);
        }
    }

    private nint MakeBuffer(void* data, int stride, int count)
    {
        var description = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)(stride * count),
            Usage = D3D11_USAGE.D3D11_USAGE_IMMUTABLE,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
            MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_BUFFER_STRUCTURED,
            StructureByteStride = (uint)stride,
        };
        var initial = new D3D11_SUBRESOURCE_DATA { pSysMem = data };
        ID3D11Buffer* buffer;
        _backend.Check(_backend.Device->CreateBuffer(&description, &initial, &buffer), "CreateBuffer");
        ID3D11ShaderResourceView* view;
        _backend.Check(_backend.Device->CreateShaderResourceView((ID3D11Resource*)buffer, null, &view), "CreateShaderResourceView");

        // The view keeps the buffer.
        _ = buffer->Release();
        return (nint)view;
    }

    private void MakeEncoded()
    {
        Make(EncodedMarkers.Size, Shaders.EncodedSizeVS, Shaders.EncodedSizePS);
        Make(EncodedMarkers.Wide, Shaders.EncodedWideVS, Shaders.EncodedWidePS);
        Make(EncodedMarkers.Packed, Shaders.EncodedPackedVS, Shaders.EncodedPackedPS);
        Make(EncodedMarkers.PackedB, Shaders.EncodedPackedBVS, Shaders.EncodedPackedBPS);

        void Make(EncodedMarkers form, ReadOnlySpan<byte> vertexCode, ReadOnlySpan<byte> pixelCode)
        {
            ID3D11VertexShader* vertex;
            ID3D11PixelShader* pixel;
            fixed (byte* code = vertexCode)
            {
                _backend.Check(_backend.Device->CreateVertexShader(code, (nuint)vertexCode.Length, null, &vertex), "CreateVertexShader");
            }

            fixed (byte* code = pixelCode)
            {
                _backend.Check(_backend.Device->CreatePixelShader(code, (nuint)pixelCode.Length, null, &pixel), "CreatePixelShader");
            }

            (_encodedVertex[(int)form], _encodedPixel[(int)form]) = ((nint)vertex, (nint)pixel);
        }
    }

    private void KeepEncoded(int slot, ReadOnlySpan<ResidentPoint> points)
    {
        if (KeepsPoints)
        {
            _keptPoints[slot] = System.Runtime.InteropServices.MemoryMarshal.Cast<ResidentPoint, ResidentPointBits>(points).ToArray();
        }
    }

    private void BindEncoded(int slot)
    {
        var context = _backend.Context;
        var vertex = (ID3D11VertexShader*)_encodedVertex[(int)EncodedForm];
        var pixel = (ID3D11PixelShader*)_encodedPixel[(int)EncodedForm];
        if (_boundVertexShader != vertex)
        {
            context->VSSetShader(vertex, null, 0);
            context->PSSetShader(pixel, null, 0);
            var colors = (ID3D11ShaderResourceView*)_colorView;
            context->VSSetShaderResources(8, 1, &colors);
            context->PSSetShaderResources(8, 1, &colors);
            _boundVertexShader = vertex;
            _boundPixelShader = pixel;
        }

        var view = (ID3D11ShaderResourceView*)_encodedViews[slot];
        context->VSSetShaderResources(7, 1, &view);
    }
}

/// <summary>Spike #517: how the runs of resident markers read their looks.</summary>
internal enum EncodedMarkers
{
    /// <summary>The product's shaders: one size and one color a run.</summary>
    None,

    /// <summary>The size from the 4 bytes, the color the run's.</summary>
    Size,

    /// <summary>The size and the color, both read in the vertex shader and carried to the pixels.</summary>
    Wide,

    /// <summary>The 4 bytes carried to the pixels and decoded there: an 8-bit color index and a 16-bit size.</summary>
    Packed,

    /// <summary>As <see cref="Packed"/> with a 16-bit position and an 8-bit size.</summary>
    PackedB,
}
