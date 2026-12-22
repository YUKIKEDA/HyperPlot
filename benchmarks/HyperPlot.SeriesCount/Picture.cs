// SPIKE (row R3g, Issue #841). Not product code.
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace HyperPlot.SeriesCount;

public static unsafe class Picture
{
    /// <summary>
    /// What an additive drawing of the lines gives: each M4 segment adds the length of its part in each pixel (a line 1 px wide,
    /// each segment blended by itself, no upper limit), so a series that goes up and down in a pixel column adds each pass.
    /// </summary>
    public static double[] Additive(Scene scene, Window v, int w, int h, int workers)
    {
        var bounds = View.Boundaries(v, w);
        var total = new double[w * h];
        var next = -1;
        Parallel.For(0, workers, new ParallelOptions { MaxDegreeOfParallelism = workers }, _ =>
        {
            var points = new M4Point[M4.MaxPointCount(w)];
            var mine = new double[w * h];
            int s;
            while ((s = Interlocked.Increment(ref next)) < scene.Key.Series)
            {
                var n = View.Extract(scene, s, bounds, points);
                for (var i = 1; i < n; i++)
                {
                    if (!points[i].BreakBefore)
                    {
                        Length(mine, w, h, Px(points[i - 1].X), Py(points[i - 1].Y), Px(points[i].X), Py(points[i].Y));
                    }
                }
            }

            lock (total)
            {
                for (var i = 0; i < total.Length; i++)
                {
                    total[i] += mine[i];
                }
            }
        });
        return total;

        double Px(double x) => (x - v.X0) / (v.X1 - v.X0) * w;
        double Py(double y) => (v.Y1 - y) / (v.Y1 - v.Y0) * h;
    }

    static void Length(double[] g, int w, int h, double ax, double ay, double bx, double by)
    {
        var (dx, dy) = (bx - ax, by - ay);
        var length = Math.Sqrt((dx * dx) + (dy * dy));
        if (length == 0)
        {
            return;
        }

        var (c, r) = ((int)Math.Floor(ax), (int)Math.Floor(ay));
        var (ic, ir) = (dx > 0 ? 1 : -1, dy > 0 ? 1 : -1);
        var tx = dx == 0 ? double.PositiveInfinity : ((dx > 0 ? c + 1 : c) - ax) / dx;
        var ty = dy == 0 ? double.PositiveInfinity : ((dy > 0 ? r + 1 : r) - ay) / dy;
        var (ux, uy) = (dx == 0 ? 0 : Math.Abs(1 / dx), dy == 0 ? 0 : Math.Abs(1 / dy));
        var t = 0.0;
        while (t < 1)
        {
            var e = Math.Min(1, Math.Min(tx, ty));
            if ((uint)c < (uint)w && (uint)r < (uint)h)
            {
                g[(r * w) + c] += (e - t) * length;
            }

            if (tx <= ty)
            {
                c += ic;
                tx += ux;
            }
            else
            {
                r += ir;
                ty += uy;
            }

            t = e;
        }
    }

    /// <summary>Grids side by side, pixel columns from to to, on the same color map: 0 is white, else t = log(1 + v) / log(1 + p99.9 of the touched pixels).</summary>
    public static double[] Panels(string path, double[][] panels, int w, int h, int from, int to)
    {
        const int Gap = 12;
        var width = (panels.Length * (to - from)) + ((panels.Length - 1) * Gap);
        var raw = new byte[h * (1 + (3 * width))];
        Array.Fill(raw, (byte)255);
        var tops = new double[panels.Length];
        for (var side = 0; side < panels.Length; side++)
        {
            var g = panels[side];
            var some = Array.FindAll(g, x => x > 0);
            Array.Sort(some);
            var top = tops[side] = some[(int)(some.Length * 0.999)];
            for (var y = 0; y < h; y++)
            {
                raw[y * (1 + (3 * width))] = 0;
                for (var x = from; x < to; x++)
                {
                    var value = g[(y * w) + x];
                    if (value <= 0)
                    {
                        continue;
                    }

                    var at = (y * (1 + (3 * width))) + 1 + (3 * (x - from + (side * (to - from + Gap))));
                    Color(Math.Min(1, Math.Log(1 + value) / Math.Log(1 + top)), raw.AsSpan(at, 3));
                }
            }
        }

        for (var y = 0; y < h; y++)
        {
            raw[y * (1 + (3 * width))] = 0;
        }

        using var f = File.Create(path);
        f.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var head = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(head, width);
        BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(4), h);
        (head[8], head[9]) = (8, 2);
        Chunk(f, "IHDR", head);
        using var z = new MemoryStream();
        using (var d = new ZLibStream(z, CompressionLevel.Optimal, true))
        {
            d.Write(raw);
        }

        Chunk(f, "IDAT", z.ToArray());
        Chunk(f, "IEND", []);
        return tops;
    }

    // Pale blue to dark blue to orange-red: light means few on the white ground.
    static void Color(double t, Span<byte> to)
    {
        ReadOnlySpan<double> stops = [214, 228, 242, 120, 170, 214, 38, 96, 164, 30, 40, 96, 200, 40, 40, 255, 176, 32];
        var p = t * 5;
        var i = Math.Min(4, (int)p);
        for (var c = 0; c < 3; c++)
        {
            to[c] = (byte)(stops[(i * 3) + c] + ((p - i) * (stops[(i * 3) + 3 + c] - stops[(i * 3) + c])));
        }
    }

    static void Chunk(Stream f, string type, byte[] data)
    {
        Span<byte> four = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(four, data.Length);
        f.Write(four);
        byte[] body = [.. Encoding.ASCII.GetBytes(type), .. data];
        f.Write(body);
        var crc = uint.MaxValue;
        foreach (var b in body)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
            }
        }

        BinaryPrimitives.WriteUInt32BigEndian(four, ~crc);
        f.Write(four);
    }
}
