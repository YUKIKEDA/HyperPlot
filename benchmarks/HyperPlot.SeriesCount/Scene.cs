// SPIKE (row R3g, Issue #841). Not product code.
using System.Runtime.InteropServices;

namespace HyperPlot.SeriesCount;

public readonly record struct SceneKey(string Kind, int Series, long Rows, bool Stored);

/// <summary>
/// S series of n rows each. Uniform x: one shared UniformColumn(n) and a Y column and pyramid a series (wide data). Stored x:
/// one long table sorted by series, whose x starts again at each series, with one pyramid (long data, rows G7c and G6b).
/// x runs over [0, 1], y over about [0, 1].
/// </summary>
public sealed unsafe class Scene : IDisposable
{
    public readonly SceneKey Key;
    public readonly int N;
    public readonly float* Y;
    public readonly double* X;
    public readonly UniformColumn? Uniform;
    readonly PlotWorkerPool _pool = new(8);
    public readonly Column<float>[] Ys;
    public readonly MinMaxPyramid<float>[] Pyramids;
    public readonly Column<double>? Xs;

    public Scene(SceneKey key)
    {
        Key = key;
        N = (int)(key.Rows / key.Series);
        var total = (long)N * key.Series;
        Y = (float*)NativeMemory.AlignedAlloc((nuint)(total * 4), 64);
        X = key.Stored ? (double*)NativeMemory.AlignedAlloc((nuint)(total * 8), 64) : null;
        Parallel.For(0, key.Series, s => Fill(s));
        if (key.Stored)
        {
            Xs = Column.Wrap(X, total);
            Ys = [Column.Wrap(Y, total)];
        }
        else
        {
            Uniform = Column.Uniform(0, 1.0 / (N - 1), N);
            Ys = new Column<float>[key.Series];
            for (var s = 0; s < key.Series; s++)
            {
                Ys[s] = Column.Wrap(Y + ((long)s * N), N);
            }
        }

        Pyramids = new MinMaxPyramid<float>[Ys.Length];
        for (var i = 0; i < Ys.Length; i++)
        {
            Pyramids[i] = _pool.BuildPyramid(Ys[i]);
        }

        foreach (var p in Pyramids)
        {
            p.Completion.Wait();
        }
    }

    public void Dispose()
    {
        foreach (var p in Pyramids)
        {
            p.Dispose();
        }

        _pool.Dispose();
        NativeMemory.AlignedFree(Y);
        NativeMemory.AlignedFree(X);
    }

    struct Rng(ulong seed)
    {
        ulong _s = (seed * 0x9E3779B97F4A7C15UL) ^ 0xD1B54A32D192ED03UL;

        public double Next()
        {
            _s += 0x9E3779B97F4A7C15UL;
            var z = _s;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return ((z ^ (z >> 31)) >> 11) * (1.0 / (1UL << 53));
        }

        public double Bell() => (Next() + Next() + Next() - 1.5) * 2;   // standard deviation 1
    }

    void Fill(int s)
    {
        var r = new Rng((ulong)s + 5);
        var y = Y + ((long)s * N);
        var kind = Key.Kind;
        if (kind == "mixed")
        {
            // Half the series smooth and near 0.35, half noisy and near 0.6, and 1 in 200 alone near the top.
            kind = s % 200 == 7 ? "outlier" : s % 2 == 0 ? "smooth-band" : "noisy-band";
        }

        var slope = 0.0;
        var (amp, f, ph) = (0.15 + (0.3 * r.Next()), 1 + (4 * r.Next()), r.Next());
        var mid = 0.5;
        var noise = 0.0;
        switch (kind)
        {
            case "noisy" or "nan-gaps" or "nan-dense": noise = 0.02; break;
            case "steep": (amp, f) = (0.45, 200 + (200 * r.Next())); break;
            case "smooth-band": (amp, f, mid) = (0.05 + (0.05 * r.Next()), 2, 0.35 + (0.03 * r.Bell())); ph *= 0.1; break;
            case "noisy-band": (amp, f, mid, noise) = (0.03, 3, 0.55 + (0.03 * r.Bell()), 0.05); ph *= 0.1; break;
            case "cross" when s % 2 == 0: (amp, slope, mid, noise) = (0, 0.5, 0.25 + (0.02 * r.Bell()), 0.05); break;
            case "cross": (amp, f, slope, mid) = (0.01, 2, -0.5, 0.75 + (0.02 * r.Bell())); break;
            case "outlier": (amp, f, mid) = (0.02, 1, 0.85 + (0.05 * r.Next())); break;
        }

        var walk = kind == "walk";
        var step = 0.25 / Math.Sqrt(N);
        var at = 0.5;
        var gap = 0;
        for (var i = 0; i < N; i++)
        {
            double v;
            if (walk)
            {
                v = at;
                at += step * r.Bell();
            }
            else
            {
                v = mid + (slope * i / N) + (amp * Math.Sin(2 * Math.PI * ((f * i / N) + ph)));
                if (noise > 0)
                {
                    v += noise * r.Bell();
                }
            }

            if (kind == "nan-dense" && r.Next() < 0.2)
            {
                v = double.NaN;
            }
            else if (kind == "nan-gaps")
            {
                if (gap == 0 && r.Next() < 0.001)
                {
                    gap = r.Next() < 0.5 ? 1 : 1 + (int)(r.Next() * N / 50);
                }

                if (gap > 0)
                {
                    gap--;
                    v = double.NaN;
                }
            }

            y[i] = (float)v;
        }

        if (X == null)
        {
            return;
        }

        // Uneven increments, 1 in 20 of them 0 (equal x).
        var x = X + ((long)s * N);
        var sum = 0.0;
        for (var i = 0; i < N; i++)
        {
            x[i] = sum;
            var u = r.Next();
            sum += u < 0.05 ? 0 : u * u * u;
        }

        var scale = 1 / x[N - 1];
        for (var i = 0; i < N; i++)
        {
            x[i] *= scale;
        }
    }
}
