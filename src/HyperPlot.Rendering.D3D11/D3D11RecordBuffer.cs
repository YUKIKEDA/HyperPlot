using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace HyperPlot.Rendering.D3D11;

/// <summary>
/// A dynamic structured buffer of a list's records and its view, for the pipelines of row K1b: written whole for each
/// <c>Draw</c>, and doubled when it is too small (design §5.3).
/// </summary>
/// <typeparam name="T">The record, laid out as its HLSL structure.</typeparam>
internal sealed unsafe class D3D11RecordBuffer<T>(D3D11Backend backend)
    where T : unmanaged
{
    private ID3D11Buffer* _buffer;
    private ID3D11ShaderResourceView* _view;

    /// <summary>Gets the view, or null before the first upload.</summary>
    internal ID3D11ShaderResourceView* View => _view;

    /// <summary>Gets the number of records the buffer holds, for the tests of its growth.</summary>
    internal int Capacity { get; private set; }

    /// <summary>Writes the records from the buffer's start; none leaves the buffer as it is.</summary>
    internal void Upload(ReadOnlySpan<T> records)
    {
        if (records.IsEmpty)
        {
            return;
        }

        if (records.Length > Capacity)
        {
            Grow(records.Length);
        }

        // The mapped memory holds Capacity records; the span bounds the copy to the records there are.
        D3D11_MAPPED_SUBRESOURCE mapped;
        backend.Check(backend.Context->Map((ID3D11Resource*)_buffer, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped), "Map");
        records.CopyTo(new Span<T>(mapped.pData, Capacity));
        backend.Context->Unmap((ID3D11Resource*)_buffer, 0);
    }

    internal void Release()
    {
        if (_view != null)
        {
            _ = _view->Release();
            _view = null;
        }

        if (_buffer != null)
        {
            _ = _buffer->Release();
            _buffer = null;
        }

        Capacity = 0;
    }

    private void Grow(int needed)
    {
        var capacity = Math.Max(needed, Math.Max(64, Capacity * 2));
        Release();
        var description = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)(capacity * sizeof(T)),
            Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
            MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_BUFFER_STRUCTURED,
            StructureByteStride = (uint)sizeof(T),
        };
        ID3D11Buffer* buffer;
        backend.Check(backend.Device->CreateBuffer(&description, null, &buffer), "CreateBuffer");
        _buffer = buffer;
        var view = new D3D11_SHADER_RESOURCE_VIEW_DESC
        {
            Format = DXGI_FORMAT.DXGI_FORMAT_UNKNOWN,
            ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_BUFFER,
        };
        view.Buffer.FirstElement = 0;
        view.Buffer.NumElements = (uint)capacity;
        ID3D11ShaderResourceView* resourceView;
        backend.Check(backend.Device->CreateShaderResourceView((ID3D11Resource*)_buffer, &view, &resourceView), "CreateShaderResourceView");
        _view = resourceView;
        Capacity = capacity;
    }
}
