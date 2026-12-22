// SPIKE (row R3g, Issue #841). Not product code.
using System.Numerics;
using System.Runtime.CompilerServices;

namespace HyperPlot.SeriesCount;

/// <summary>
/// The rule. Pixel column k is [b_k, b_k+1) in data x (M4's boundaries); y is in pixels, down. In a pixel column, a connected
/// piece of the line (between breaks) covers the rows floor(lo) to floor(hi) of its vertical extent [lo, hi], the points where
/// it crosses the column's two boundaries included. That is every pixel the ideal line of no width touches. A piece of one
/// point covers its pixel. The rows of one series in one column are a union, so a series counts at most once a pixel.
/// </summary>
public enum Sink
{
    /// <summary>+1 at the first row and -1 past the last, summed down at the end; the grid is by rows.</summary>
    Diff,

    /// <summary>+1 at each pixel; the grid is by columns, so that the rows of an interval are contiguous.</summary>
    Touch,

    /// <summary>
    /// Normalized: a series weighs 1 in every pixel column it crosses inside the view, spread evenly over the visible pixels it
    /// covers there (Moritz and Fisher, DenseLines). Fixed point, 32 bits, 2^-18 a unit: the weight of a pixel is rounded once
    /// and the same integer is added and taken away, so every sum returns to exactly 0. A series' column total is off by at
    /// most n / 2 units for n covered pixels (0.21 % at 1,080); 16,383 series fit.
    /// </summary>
    Norm,
}

public unsafe struct Walker(double* b, int w, int h, short* grid, Sink sink)
{
    readonly double* _b = b;
    readonly short* _g = grid;
    readonly int _w = w, _h = h;
    readonly Sink _sink = sink;
    int _pc;                 // column of the previous point
    double _px, _py;         // previous point
    bool _has;               // the piece is open
    double _lo, _hi;         // extent of the open piece in its column
    int _pendCol = -1, _pend;
    int[] _rows = new int[128];
    public const int One = 1 << 18;
    public long Deposits, Rows, Points;

    public void Break()
    {
        if (_has && (uint)_pc < (uint)_w)
        {
            Close(_pc);
        }

        _has = false;
    }

    public void End()
    {
        Break();
        Commit();
        _pendCol = -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Extend(double y)
    {
        _lo = Math.Min(_lo, y);
        _hi = Math.Max(_hi, y);
    }

    public void Point(double x, double y, int col)
    {
        if (!_has)
        {
            _has = true;
            _lo = _hi = y;
        }
        else if (col == _pc)
        {
            Extend(y);
        }
        else
        {
            var slope = (y - _py) / (x - _px);
            var from = _pc + 1;
            var yb = _py + (slope * (_b[from] - _px));
            if (_pc >= 0)
            {
                Extend(yb);
                Close(_pc);
            }

            var to = Math.Min(col, _w);
            for (var k = from; k < to; k++)
            {
                var ye = _py + (slope * (_b[k + 1] - _px));
                _lo = Math.Min(yb, ye);
                _hi = Math.Max(yb, ye);
                Close(k);
                yb = ye;
            }

            _lo = Math.Min(yb, y);
            _hi = Math.Max(yb, y);
        }

        _pc = col;
        _px = x;
        _py = y;
    }

    // The piece leaves column k (or ends in it).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    void Close(int k)
    {
        if (k != _pendCol)
        {
            if (_pend > 0)
            {
                Commit();
            }

            _pendCol = k;
        }

        if (!(_hi >= 0 && _lo < _h))
        {
            return;
        }

        if (_pend * 2 == _rows.Length)
        {
            Array.Resize(ref _rows, _rows.Length * 2);
        }

        _rows[_pend * 2] = (int)Math.Max(_lo, 0);
        _rows[(_pend * 2) + 1] = (int)Math.Min(_hi, _h - 1);
        _pend++;
    }

    void Commit()
    {
        if (_pend == 0)
        {
            return;
        }

        if (_pend == 1)
        {
            Deposit(_pendCol, _rows[0], _rows[1], _rows[1] - _rows[0] + 1);
            _pend = 0;
            return;
        }

        // Several pieces in one column (NaN between them): their union.
        var pairs = System.Runtime.InteropServices.MemoryMarshal.Cast<int, (int A, int B)>(_rows.AsSpan(0, _pend * 2));
        for (var i = 1; i < pairs.Length; i++)
        {
            var it = pairs[i];
            var j = i - 1;
            for (; j >= 0 && pairs[j].A > it.A; j--)
            {
                pairs[j + 1] = pairs[j];
            }

            pairs[j + 1] = it;
        }

        // Merged in place, so that the pixels covered are known before the first deposit.
        var m = 0;
        for (var i = 1; i < pairs.Length; i++)
        {
            if (pairs[i].A <= pairs[m].B + 1)
            {
                pairs[m].B = Math.Max(pairs[m].B, pairs[i].B);
            }
            else
            {
                pairs[++m] = pairs[i];
            }
        }

        var covered = 0;
        foreach (var (p, q) in pairs[..(m + 1)])
        {
            covered += q - p + 1;
        }

        foreach (var (p, q) in pairs[..(m + 1)])
        {
            Deposit(_pendCol, p, q, covered);
        }

        _pend = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    void Deposit(int col, int first, int last, int covered)
    {
        Deposits++;
        Rows += last - first + 1;
        if (_sink == Sink.Diff)
        {
            _g[((long)first * _w) + col]++;
            _g[((long)(last + 1) * _w) + col]--;
        }
        else if (_sink == Sink.Norm)
        {
            var q = (One + (covered >> 1)) / covered;
            var g = (int*)_g;
            g[((long)first * _w) + col] += q;
            g[((long)(last + 1) * _w) + col] -= q;
        }
        else
        {
            var p = _g + ((long)col * _h) + first;
            var n = last - first + 1;
            for (; n >= Vector<short>.Count; n -= Vector<short>.Count, p += Vector<short>.Count)
            {
                (Vector.Load(p) + Vector<short>.One).Store(p);
            }

            for (; n > 0; n--, p++)
            {
                (*p)++;
            }
        }
    }
}
