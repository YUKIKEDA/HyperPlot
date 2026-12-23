using HyperPlot.Rendering.D3D11;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace HyperPlot.E2E;

/// <summary>
/// Times the passes of the one solid polyline a frame draws in three dimensions (design §9 "3D の小さい道（行 K1）", Issue #857):
/// a timestamp before the coverage and after each pass, in a ring of sets read frames later without a wait.
/// </summary>
internal sealed unsafe class LinePassTimer : IDisposable
{
    private const int Sets = 8;
    private const int Marks = 5;
    private readonly D3D11Backend _backend;
    private readonly nint[] _disjoint = new nint[Sets];
    private readonly nint[] _stamps = new nint[Sets * Marks];
    private readonly int[] _frames = new int[Sets];
    private readonly int _passes;
    private readonly double[][] _times;
    private int _oldest;
    private int _pending;
    private int _frame;
    private bool _open;

    /// <summary>Makes the queries, and takes the pipeline's hook until it is disposed.</summary>
    /// <param name="backend">The backend.</param>
    /// <param name="passes">The passes a polyline has: 3, or 4 when it writes its depth.</param>
    /// <param name="frames">The number of frames.</param>
    public LinePassTimer(D3D11Backend backend, int passes, int frames)
    {
        (_backend, _passes, _times) = (backend, passes, new double[passes][]);
        for (var i = 0; i < passes; i++)
        {
            _times[i] = new double[frames];
            Array.Fill(_times[i], double.NaN);
        }

        for (var i = 0; i < Sets; i++)
        {
            _disjoint[i] = Query(D3D11_QUERY.D3D11_QUERY_TIMESTAMP_DISJOINT);
        }

        for (var i = 0; i < _stamps.Length; i++)
        {
            _stamps[i] = Query(D3D11_QUERY.D3D11_QUERY_TIMESTAMP);
        }

        backend.Lines3D.TestPassed = Passed;
    }

    /// <summary>Gets the milliseconds of each pass at each frame, NaN where they were not read.</summary>
    public double[][] Times => _times;

    /// <summary>Names the frame about to draw, after reading the sets that are ready.</summary>
    public void Begin(int frame)
    {
        _frame = frame;
        while (_pending > 0 && Read(_oldest))
        {
            _oldest = (_oldest + 1) % Sets;
            _pending--;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _backend.Lines3D.TestPassed = null;
        foreach (var query in (IEnumerable<nint>)[.. _disjoint, .. _stamps])
        {
            _ = ((ID3D11Query*)query)->Release();
        }
    }

    private void Passed(int pass)
    {
        var set = (_oldest + _pending) % Sets;
        if (pass == 0)
        {
            _open = _pending < Sets;
            if (_open)
            {
                _backend.Context->Begin((ID3D11Asynchronous*)_disjoint[set]);
            }
        }

        if (!_open)
        {
            return;
        }

        _backend.Context->End((ID3D11Asynchronous*)_stamps[(set * Marks) + pass]);
        if (pass == _passes)
        {
            _backend.Context->End((ID3D11Asynchronous*)_disjoint[set]);
            _frames[set] = _frame;
            _pending++;
            _open = false;
        }
    }

    private bool Read(int set)
    {
        D3D11_QUERY_DATA_TIMESTAMP_DISJOINT info;
        if (!Data(_disjoint[set], &info, (uint)sizeof(D3D11_QUERY_DATA_TIMESTAMP_DISJOINT)))
        {
            return false;
        }

        var stamps = stackalloc ulong[Marks];
        for (var i = 0; i <= _passes; i++)
        {
            if (!Data(_stamps[(set * Marks) + i], &stamps[i], sizeof(ulong)))
            {
                return false;
            }
        }

        for (var i = 0; i < _passes && !info.Disjoint; i++)
        {
            _times[i][_frames[set]] = (stamps[i + 1] - stamps[i]) * 1000.0 / info.Frequency;
        }

        return true;
    }

    private bool Data(nint query, void* data, uint size)
    {
        var result = _backend.Context->GetData((ID3D11Asynchronous*)query, data, size, (uint)D3D11_ASYNC_GETDATA_FLAG.D3D11_ASYNC_GETDATA_DONOTFLUSH);
        _backend.Check(result, "GetData");
        return result == S.S_OK;
    }

    private nint Query(D3D11_QUERY kind)
    {
        var description = new D3D11_QUERY_DESC { Query = kind };
        ID3D11Query* query;
        _backend.Check(_backend.Device->CreateQuery(&description, &query), "CreateQuery");
        return (nint)query;
    }
}
