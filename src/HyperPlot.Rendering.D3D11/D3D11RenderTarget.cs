using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace HyperPlot.Rendering.D3D11;

/// <summary>
/// An offscreen render target (design §5.3): <c>B8G8R8A8_UNORM</c>, premultiplied alpha, no MSAA, the sRGB values as they
/// are. Its staging texture for readback is made once and reused.
/// </summary>
internal sealed unsafe class D3D11RenderTarget : IRenderTarget, IDeviceResource
{
    private readonly D3D11Backend _backend;
    private ID3D11Texture2D* _texture;
    private ID3D11RenderTargetView* _view;
    private ID3D11Texture2D* _staging;
    private ID3D11Texture2D* _coverage;
    private ID3D11RenderTargetView* _coverageView;
    private ID3D11ShaderResourceView* _coverageResourceView;
    private ID3D11Texture2D* _mask;
    private ID3D11UnorderedAccessView* _maskAccess;
    private ID3D11ShaderResourceView* _maskResourceView;
    private ID3D11Texture2D* _sums;
    private ID3D11RenderTargetView* _sumsView;
    private ID3D11ShaderResourceView* _sumsResourceView;
    private bool _disposed;

    internal D3D11RenderTarget(D3D11Backend backend, RenderTargetDescription description)
    {
        _backend = backend;
        Description = description;
        try
        {
            MakeResources();
        }
        catch
        {
            // The backend does not hold the target yet, so nothing else would release what was made before the failure.
            ReleaseResources();
            throw;
        }
    }

    /// <inheritdoc />
    public RenderTargetDescription Description { get; }

    internal ID3D11RenderTargetView* View => _view;

    /// <summary>Gets the color texture, which the host's surfaces copy (design §7.2).</summary>
    internal ID3D11Texture2D* Texture => _texture;

    /// <summary>Gets the view of the R8 coverage texture as a target: the polylines' pass 1 and 3 (design §5.3).</summary>
    internal ID3D11RenderTargetView* CoverageView => _coverageView;

    /// <summary>Gets the view of the R8 coverage texture as a shader resource: the polylines' pass 2.</summary>
    internal ID3D11ShaderResourceView* CoverageResourceView => _coverageResourceView;

    /// <summary>Gets the 32-sample mask of the polylines that are not round, made the first time one is drawn (design §5.3).</summary>
    internal ID3D11UnorderedAccessView* MaskAccess
    {
        get
        {
            EnsureMask();
            return _maskAccess;
        }
    }

    /// <summary>Gets the mask as a shader resource, for the color pass.</summary>
    internal ID3D11ShaderResourceView* MaskResourceView
    {
        get
        {
            EnsureMask();
            return _maskResourceView;
        }
    }

    /// <summary>Gets a value indicating whether the mask has been made, for the tests that it is made only when needed.</summary>
    internal bool HasMask => _mask != null;

    /// <summary>
    /// Gets the float32 sums of the densities of a layer's parts as a target, made the first time a category density is drawn
    /// (design §5.3, row R3d1). They are 0 outside a layer's additions and their resolve.
    /// </summary>
    internal ID3D11RenderTargetView* SumsView
    {
        get
        {
            EnsureSums();
            return _sumsView;
        }
    }

    /// <summary>Gets the sums as a shader resource, for the resolve.</summary>
    internal ID3D11ShaderResourceView* SumsResourceView
    {
        get
        {
            EnsureSums();
            return _sumsResourceView;
        }
    }

    /// <summary>Gets a value indicating whether the sums have been made, for the tests that they are made only when needed.</summary>
    internal bool HasSums => _sums != null;

    /// <inheritdoc />
    public void Clear(Color color)
    {
        ThrowIfDisposed();
        using var frame = _backend.BeginSending();

        // The integer premultiplied value k, written as k / 255: the GPU's float-to-UNORM rounding gives back k exactly.
        var a = color.A;
        var rgba = stackalloc float[]
        {
            Premultiplied.Multiply(color.R, a) / 255f,
            Premultiplied.Multiply(color.G, a) / 255f,
            Premultiplied.Multiply(color.B, a) / 255f,
            a / 255f,
        };
        _backend.Context->ClearRenderTargetView(_view, rgba);
    }

    /// <inheritdoc />
    public void ReadPixels(Span<byte> destination)
    {
        ThrowIfDisposed();
        var width = Description.Width;
        var height = Description.Height;
        if (destination.Length < width * height * 4)
        {
            throw new ArgumentException(
                $"The destination holds {destination.Length} bytes; the target needs {width * height * 4}.",
                nameof(destination)
            );
        }

        using var frame = _backend.BeginSending();
        var context = _backend.Context;
        context->CopyResource((ID3D11Resource*)_staging, (ID3D11Resource*)_texture);

        // Map waits for the GPU: the headless readback the caller asked for (invariant 7).
        D3D11_MAPPED_SUBRESOURCE mapped;
        _backend.Check(context->Map((ID3D11Resource*)_staging, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped), "Map");
        try
        {
            // The mapped rows are RowPitch bytes apart and hold width BGRA pixels each; the spans bound every read.
            var source = new ReadOnlySpan<byte>(mapped.pData, (int)(mapped.RowPitch * (uint)(height - 1)) + (width * 4));
            for (var y = 0; y < height; y++)
            {
                var row = source.Slice((int)(y * mapped.RowPitch), width * 4);
                var output = destination.Slice(y * width * 4, width * 4);
                for (var x = 0; x < width * 4; x += 4)
                {
                    var alpha = row[x + 3];
                    output[x] = Premultiplied.Divide(row[x + 2], alpha);
                    output[x + 1] = Premultiplied.Divide(row[x + 1], alpha);
                    output[x + 2] = Premultiplied.Divide(row[x], alpha);
                    output[x + 3] = alpha;
                }
            }
        }
        finally
        {
            context->Unmap((ID3D11Resource*)_staging, 0);
        }
    }

    /// <summary>Releases the textures and removes the target from its backend.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ReleaseResources();
        _backend.Remove(this);
    }

    /// <summary>Makes the textures from the description and clears them to transparent (design §5.3).</summary>
    public void MakeResources()
    {
        var device = _backend.Device;
        var description = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)Description.Width,
            Height = (uint)Description.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC(1, 0),
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE),
        };
        ID3D11Texture2D* texture;
        _backend.Check(device->CreateTexture2D(&description, null, &texture), "CreateTexture2D");
        _texture = texture;

        ID3D11RenderTargetView* view;
        _backend.Check(device->CreateRenderTargetView((ID3D11Resource*)_texture, null, &view), "CreateRenderTargetView");
        _view = view;

        description.Usage = D3D11_USAGE.D3D11_USAGE_STAGING;
        description.BindFlags = 0;
        description.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
        ID3D11Texture2D* staging;
        _backend.Check(device->CreateTexture2D(&description, null, &staging), "CreateTexture2D");
        _staging = staging;

        // The coverage of the polylines' passes: one byte a pixel, as large as the target (design §5.3).
        description.Format = DXGI_FORMAT.DXGI_FORMAT_R8_UNORM;
        description.Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT;
        description.CPUAccessFlags = 0;
        description.BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE);
        ID3D11Texture2D* coverage;
        _backend.Check(device->CreateTexture2D(&description, null, &coverage), "CreateTexture2D");
        _coverage = coverage;
        ID3D11RenderTargetView* coverageView;
        _backend.Check(device->CreateRenderTargetView((ID3D11Resource*)_coverage, null, &coverageView), "CreateRenderTargetView");
        _coverageView = coverageView;
        ID3D11ShaderResourceView* coverageResourceView;
        _backend.Check(device->CreateShaderResourceView((ID3D11Resource*)_coverage, null, &coverageResourceView), "CreateShaderResourceView");
        _coverageResourceView = coverageResourceView;

        // D3D11 leaves a new texture's contents undefined; transparent is what a read right after sees, and the coverage
        // starts at 0 for the first polyline.
        var transparent = stackalloc float[4];
        _backend.Context->ClearRenderTargetView(_view, transparent);
        _backend.Context->ClearRenderTargetView(_coverageView, transparent);
    }

    /// <summary>Releases the textures; the description stays, so that the backend can make them again.</summary>
    public void ReleaseResources()
    {
        Release(ref _sumsResourceView);
        Release(ref _sumsView);
        Release(ref _sums);
        Release(ref _maskResourceView);
        Release(ref _maskAccess);
        Release(ref _mask);
        Release(ref _coverageResourceView);
        Release(ref _coverageView);
        Release(ref _coverage);
        Release(ref _view);
        Release(ref _staging);
        Release(ref _texture);
    }

    /// <summary>
    /// Makes the mask the first time a polyline that is not round is drawn on this target, and again after a loss: 4 bytes a
    /// pixel, cleared to 0 (design §5.3).
    /// </summary>
    private void EnsureMask()
    {
        if (_mask != null)
        {
            return;
        }

        var device = _backend.Device;
        var description = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)Description.Width,
            Height = (uint)Description.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT.DXGI_FORMAT_R32_UINT,
            SampleDesc = new DXGI_SAMPLE_DESC(1, 0),
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_UNORDERED_ACCESS | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE),
        };
        ID3D11Texture2D* mask;
        _backend.Check(device->CreateTexture2D(&description, null, &mask), "CreateTexture2D");
        _mask = mask;
        ID3D11UnorderedAccessView* access;
        _backend.Check(device->CreateUnorderedAccessView((ID3D11Resource*)_mask, null, &access), "CreateUnorderedAccessView");
        _maskAccess = access;
        ID3D11ShaderResourceView* view;
        _backend.Check(device->CreateShaderResourceView((ID3D11Resource*)_mask, null, &view), "CreateShaderResourceView");
        _maskResourceView = view;
        var zero = stackalloc uint[4];
        _backend.Context->ClearUnorderedAccessViewUint(_maskAccess, zero);
    }

    /// <summary>
    /// Makes the density sums the first time they are needed on this target, and again after a loss: 16 bytes a pixel,
    /// cleared to 0 (design §5.3, row R3d1).
    /// </summary>
    private void EnsureSums()
    {
        if (_sumsResourceView != null)
        {
            return;
        }

        var device = _backend.Device;
        var description = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)Description.Width,
            Height = (uint)Description.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT,
            SampleDesc = new DXGI_SAMPLE_DESC(1, 0),
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE),
        };

        // Set together at the end: a failure leaves none, and the next draw makes them all.
        ID3D11Texture2D* sums = null;
        ID3D11RenderTargetView* target = null;
        ID3D11ShaderResourceView* view = null;
        try
        {
            _backend.Check(device->CreateTexture2D(&description, null, &sums), "CreateTexture2D");
            _backend.Check(device->CreateRenderTargetView((ID3D11Resource*)sums, null, &target), "CreateRenderTargetView");
            _backend.Check(device->CreateShaderResourceView((ID3D11Resource*)sums, null, &view), "CreateShaderResourceView");
        }
        catch
        {
            Release(ref view);
            Release(ref target);
            Release(ref sums);
            throw;
        }

        _sums = sums;
        _sumsView = target;
        _sumsResourceView = view;
        var zero = stackalloc float[4];
        _backend.Context->ClearRenderTargetView(_sumsView, zero);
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

    internal bool BelongsTo(D3D11Backend backend) => _backend == backend;

    internal void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _backend.ThrowIfDisposed();
    }
}
