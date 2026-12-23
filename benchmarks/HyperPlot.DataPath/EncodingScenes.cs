using System.Diagnostics;
using System.Globalization;
using HyperPlot.E2E;
using HyperPlot.Rendering;

namespace HyperPlot.DataPath;

/// <summary>
/// The scenes of row R3d2 (docs/benchmarks/r3d2-encoding.md): the time and the memory of the encodings of a scatter layer's
/// points over a complete index, and the pictures of a density colored by the means of its bins.
/// </summary>
internal static class EncodingScenes
{
    private const int Workers = 8;

    // The pictures are this many pixels wide and high.
    private const int PictureSide = 1_024;

    /// <summary>
    /// Builds an index and then, for each round, the encodings of a color, of a color and a size, of a color of which one
    /// value in 64 is missing, and again after a change of the values. Prints the time of each stage and the cores in use.
    /// </summary>
    internal static void Build(Options options)
    {
        using var data = new Data(options);
        using var pool = new PlotWorkerPool(options.Workers > 0 ? options.Workers : Workers);
        var clock = Stopwatch.GetTimestamp();
        var load = MachineLoad.Now();
        using var index = pool.BuildSpatialIndex(data.X, data.Y, new SpatialIndexInput { Rows = RowRange.All, TempFolder = options.Temp });
        index.Completion.Wait();
        Print($"index seconds={Stopwatch.GetElapsedTime(clock).TotalSeconds:F3} {Load(load)}");
        var points = index.Acquire();
        try
        {
            Print(
                $"points={points.PointCount} table_bytes={points.Rows.Length * 32L} count_bytes={points.Tiles!.ByteCount} count_tiles={points.Tiles.TileCount}"
            );
            (string Name, PointEncodingInput Input)[] forms =
            [
                ("color", new PointEncodingInput(data.Values, null, Data.Map(size: false))),
                ("color-size", new PointEncodingInput(data.Values, data.Sizes, Data.Map(size: true))),
                ("missing", new PointEncodingInput(data.Gaps, null, Data.Map(size: false))),
            ];

            // The first round pays for the pages of the process and is printed as round 0.
            for (var round = 0; round <= 3; round++)
            {
                // The order of the forms turns with the round.
                for (var form = 0; form < forms.Length; form++)
                {
                    var (name, input) = forms[(form + round) % forms.Length];
                    Encode(pool, points, input, name, round, data);
                }
            }
        }
        finally
        {
            points.Release();
        }
    }

    /// <summary>
    /// Paints a density colored by the mean of each bin, over the whole square and a zoom of it: the colors from bins as fine
    /// as those of the counts, and from the 2 × 2 of them that the tiles of the means keep. The opacity is that of the counts
    /// in both. The means of the coarse picture are checked against the tiles where a tile has the bin.
    /// </summary>
    internal static void Pictures(Options options)
    {
        using var data = new Data(options);
        using var pool = new PlotWorkerPool(options.Workers > 0 ? options.Workers : Workers);
        using var index = pool.BuildSpatialIndex(data.X, data.Y, new SpatialIndexInput { Rows = RowRange.All });
        index.Completion.Wait();
        var points = index.Acquire();
        using var encodings = pool.BuildPointEncodings(points, new PointEncodingInput(data.Values, null, Data.Map(size: false)));
        encodings.Completion.Wait();
        var encoded = encodings.Acquire();
        try
        {
            var cluster = Array.Find(PointFiles.ClusterShapes(options.Seed), shape => shape.Sigma is > 8_000 and < 30_000);
            var (cx, cy) = options.Distribution == "clustered" ? (cluster.X, cluster.Y) : (4e5, 6e5);
            var name = string.Create(CultureInfo.InvariantCulture, $"{options.Distribution}-1e{(int)Math.Log10(options.Points)}");
            Paint(options, points, encoded, data, $"{name}-whole", PointFiles.Side / 2, PointFiles.Side / 2, PointFiles.Side, (cx, cy));
            Paint(options, points, encoded, data, $"{name}-zoom", cx, cy, PointFiles.Side / 6, (cx, cy));
        }
        finally
        {
            encoded.Release();
            points.Release();
        }
    }

    private static void Encode(PlotWorkerPool pool, SpatialSnapshot points, in PointEncodingInput input, string name, int round, Data data)
    {
        var recorder = new Recorder();
        var tuning = PointEncodingTuning.Default with { JobEnded = recorder.Add };
        var load = MachineLoad.Now();
        recorder.Begin();
        using var made = pool.BuildPointEncodings(points, input, tuning, SpatialCopyAllocator.Default);
        made.Completion.Wait();
        Report("first", made, recorder, load);
        for (var again = 0; again < 2; again++)
        {
            // The first change finds the codes of the build before it borrowed by no one, but not yet given back.
            load = MachineLoad.Now();
            recorder.Begin();
            ((Column<float>)input.Color!).Invalidate();
            made.WhenComplete().Wait();
            Report($"again{again + 1}", made, recorder, load);
        }

        void Report(string which, PointEncodings encodings, Recorder jobs, MachineLoad.Mark mark)
        {
            var snapshot = encodings.Acquire();
            var means = snapshot.Means!;
            var source = points.PointCount * 12.0;
            Print(
                $"round={round} form={name} build={which} {jobs.Stages()} code_bytes={snapshot.CodeBytes} mean_tiles={means.TileCount} mean_bytes={means.ByteCount} stopped={means.StoppedLevel} all_percent={100 * ((points.Rows.Length * 32L) + points.Tiles!.ByteCount + means.ByteCount) / source:F2} drawn={snapshot.DrawnCount} {Load(mark)}"
            );
            snapshot.Release();
        }
    }

    private static void Paint(
        Options options,
        SpatialSnapshot points,
        PointEncodingSnapshot encoded,
        Data data,
        string name,
        double cx,
        double cy,
        double side,
        (double X, double Y) crop
    )
    {
        // The level whose bins are 1 to 2 pixels wide in the view, as the layer picks it.
        var (xr, yr) = (points.XRange, points.YRange);
        var level = (int)Math.Floor(Math.Log2((xr.Upper - xr.Lower) / (side / PictureSide)));
        var (x0, y0) = (cx - (side / 2) - xr.Origin - xr.Lower, cy - (side / 2) - yr.Origin - yr.Lower);
        var (binX, binY) = ((xr.Upper - xr.Lower) / Math.Pow(2, level), (yr.Upper - yr.Lower) / Math.Pow(2, level));
        var (firstX, firstY) = ((long)Math.Floor(x0 / binX) & ~1L, (long)Math.Floor(y0 / binY) & ~1L);
        var (across, down) = ((int)((long)((x0 + side) / binX) - firstX + 2), (int)((long)((y0 + side) / binY) - firstY + 2));
        var (sums, counts) = (new double[(across + 2) * (down + 2)], new long[(across + 2) * (down + 2)]);
        var width = across + 2;
        var gate = new Lock();
        Parallel.For(0, 8, part =>
        {
            var (mySums, myCounts) = (new double[sums.Length], new long[counts.Length]);
            var count = data.X.Length;
            for (var row = count * part / 8; row < count * (part + 1) / 8; row++)
            {
                var bx = (long)Math.Floor((data.Xs[row] - (double)xr.Origin - xr.Lower) / binX) - firstX;
                var by = (long)Math.Floor((data.Ys[row] - (double)yr.Origin - yr.Lower) / binY) - firstY;
                if (bx >= 0 && by >= 0 && bx < across && by < down)
                {
                    mySums[(by * width) + bx] += data.Vs[row];
                    myCounts[(by * width) + bx]++;
                }
            }

            lock (gate)
            {
                for (var bin = 0; bin < sums.Length; bin++)
                {
                    sums[bin] += mySums[bin];
                    counts[bin] += myCounts[bin];
                }
            }
        });

        var (matched, apart) = Compare(points, encoded, level, firstX, firstY, across, down, width, sums, counts);
        var top = counts.Max();
        var (fine, coarse, differs) = (new byte[PictureSide * PictureSide * 4], new byte[PictureSide * PictureSide * 4], 0L);
        var (largestStep, steps, drawn) = (0, 0L, 0L);
        for (var py = 0; py < PictureSide; py++)
        {
            for (var px = 0; px < PictureSide; px++)
            {
                // The least y is the last row of the picture.
                var bx = (int)((long)Math.Floor((x0 + ((px + 0.5) * side / PictureSide)) / binX) - firstX);
                var by = (int)((long)Math.Floor((y0 + ((PictureSide - py - 0.5) * side / PictureSide)) / binY) - firstY);
                var bin = (by * width) + bx;
                var at = ((py * PictureSide) + px) * 4;
                var opacity = DensityMath.Position(DensityNorm.Log, counts[bin], top);
                if (counts[bin] == 0)
                {
                    fine.AsSpan(at, 4).Fill(255);
                    coarse.AsSpan(at, 4).Fill(255);
                    continue;
                }

                var corner = ((by & ~1) * width) + (bx & ~1);
                var (four, sum) = (
                    counts[corner] + counts[corner + 1] + counts[corner + width] + counts[corner + width + 1],
                    sums[corner] + sums[corner + 1] + sums[corner + width] + sums[corner + width + 1]
                );
                var (own, shared) = (sums[bin] / counts[bin], sum / four);
                Put(fine.AsSpan(at, 4), ColorMaps.Viridis.Map(own), opacity);
                Put(coarse.AsSpan(at, 4), ColorMaps.Viridis.Map(shared), opacity);
                var step = Math.Abs((int)(own * 256) - (int)(shared * 256));
                (largestStep, steps, drawn) = (Math.Max(largestStep, step), steps + step, drawn + 1);
                differs += step > 8 ? 1 : 0;
            }
        }

        // The first pixel of a crop as wide as a quarter of the picture, whose middle is this far from the middle of the view.
        int At(double off) => Math.Clamp((int)(((off / side) + 0.375) * PictureSide), 0, PictureSide * 3 / 4);

        var folder = options.Temp ?? ".";
        Write(Path.Combine(folder, $"{name}-full.png"), fine, PictureSide, PictureSide);
        Write(Path.Combine(folder, $"{name}-half.png"), coarse, PictureSide, PictureSide);
        Write(
            Path.Combine(folder, $"{name}-compare.png"),
            Crops(fine, coarse, At(crop.X - cx), At(cy - crop.Y)),
            (2 * PictureSide) + 16,
            PictureSide
        );
        Print(
            $"picture={name} bin_level={level} bin_pixels={binX * PictureSide / side:F2} top={top} points_a_bin={(double)counts.Sum() / Math.Max(1, counts.Count(c => c > 0)):F1} pixels={drawn} mean_step={(double)steps / Math.Max(1, drawn):F2} largest_step={largestStep} over_8_steps%={100.0 * differs / Math.Max(1, drawn):F2} checked_bins={matched} largest_difference={apart:E2}"
        );
    }

    // The means of the tiles against those of the loop, where the cell of a bin has a tile.
    private static (long Bins, double Largest) Compare(
        SpatialSnapshot points,
        PointEncodingSnapshot encoded,
        int level,
        long firstX,
        long firstY,
        int across,
        int down,
        int width,
        double[] sums,
        long[] counts
    )
    {
        var (matched, largest) = (0L, 0.0);
        for (var y = 0; y + 1 < down; y += 2)
        {
            for (var x = 0; x + 1 < across; x += 2)
            {
                var (cellX, cellY) = ((firstX + x) >> 8, (firstY + y) >> 8);
                if (level < 8 || firstX + x < 0 || firstY + y < 0 || (firstX + x) >> level != 0 || (firstY + y) >> level != 0)
                {
                    continue;
                }

                var code = SpatialCode.Interleave((uint)cellX, (uint)cellY);
                if (!encoded.Means!.TryGetTile(code, level - 8, out var tile))
                {
                    continue;
                }

                var at = (y * width) + x;
                var count = counts[at] + counts[at + 1] + counts[at + width] + counts[at + width + 1];
                var (tx, ty) = ((int)((firstX + x) & 255) / 2, (int)((firstY + y) & 255) / 2);
                if (count == 0 || (long)tile.CountAt(tx, ty) != count)
                {
                    continue;
                }

                matched++;
                largest = Math.Max(
                    largest,
                    Math.Abs(tile.MeanAt(tx, ty) - ((sums[at] + sums[at + 1] + sums[at + width] + sums[at + width + 1]) / count))
                );
            }
        }

        return (matched, largest);
    }

    // 256 × 256 pixels of the two pictures around the same place, 4 times as large, side by side: full on the left.
    private static byte[] Crops(byte[] fine, byte[] coarse, int left, int above)
    {
        const int Wide = (2 * PictureSide) + 16;
        var both = new byte[Wide * PictureSide * 4];
        both.AsSpan().Fill(255);
        for (var y = 0; y < PictureSide; y++)
        {
            for (var x = 0; x < PictureSide; x++)
            {
                var source = (((above + (y / 4)) * PictureSide) + left + (x / 4)) * 4;
                fine.AsSpan(source, 4).CopyTo(both.AsSpan(((y * Wide) + x) * 4));
                coarse.AsSpan(source, 4).CopyTo(both.AsSpan(((y * Wide) + PictureSide + 16 + x) * 4));
            }
        }

        return both;
    }

    private static void Put(Span<byte> pixel, Color color, double opacity)
    {
        pixel[0] = (byte)Math.Round((color.R * opacity) + (255 * (1 - opacity)));
        pixel[1] = (byte)Math.Round((color.G * opacity) + (255 * (1 - opacity)));
        pixel[2] = (byte)Math.Round((color.B * opacity) + (255 * (1 - opacity)));
        pixel[3] = 255;
    }

    private static void Write(string path, byte[] pixels, int width, int height)
    {
        using var stream = File.Create(path);
        PngWriter.Write(stream, pixels, width, height);
    }

    private static string Load(MachineLoad.Mark mark)
    {
        var (others, own) = MachineLoad.CoresSince(mark);
        return string.Create(CultureInfo.InvariantCulture, $"others={others:F1} own={own:F1}");
    }

    private static void Print(FormattableString line) => Console.WriteLine(line.ToString(CultureInfo.InvariantCulture));

    /// <summary>The points of a distribution in memory, a value for the color and one for the size of each, and the scales.</summary>
    private sealed class Data : IDisposable
    {
        public Data(Options options)
        {
            var count = checked((int)options.Points);
            var prefix = Path.Combine(options.Temp ?? Path.GetTempPath(), $"r3d2-{Environment.ProcessId}");
            var (xPath, yPath) = PointFiles.Paths(prefix);
            try
            {
                PointFiles.Write(prefix, count, options.Seed, options.Distribution);
                (Xs, Ys) = (Read(xPath, count), Read(yPath, count));
            }
            finally
            {
                File.Delete(xPath);
                File.Delete(yPath);
            }

            (Vs, var sizes, var gaps) = (new float[count], new float[count], new float[count]);
            var vs = Vs;
            Parallel.For(0, 64, part =>
            {
                for (var i = (long)count * part / 64; i < (long)count * (part + 1) / 64; i++)
                {
                    // Waves over x and y, rings with an edge, and noise of a point's own: shapes wider and finer than a bin.
                    var noise = Hash(i);
                    var wave = 0.5 + (0.25 * Math.Sin(Xs[i] / 6e4)) + (0.25 * Math.Cos(Ys[i] / 4e4));
                    var ring = ((long)(Math.Sqrt(((Xs[i] - 4e5) * (Xs[i] - 4e5)) + ((Ys[i] - 6e5) * (Ys[i] - 6e5))) / 8e3) & 1) == 0 ? 0.2 : 0;
                    vs[i] = (float)((0.5 * wave) + ring + (0.3 * noise));
                    sizes[i] = (float)noise;
                    gaps[i] = (i & 63) == 0 ? float.NaN : vs[i];
                }
            });
            (X, Y, Values, Sizes, Gaps) = (Column.Wrap(Xs), Column.Wrap(Ys), Column.Wrap(vs), Column.Wrap(sizes), Column.Wrap(gaps));
        }

        public float[] Xs { get; }

        public float[] Ys { get; }

        public float[] Vs { get; }

        public Column<float> X { get; }

        public Column<float> Y { get; }

        public Column<float> Values { get; }

        public Column<float> Sizes { get; }

        public Column<float> Gaps { get; }

        public static PointEncodingMap Map(bool size) => new(new ColorAxis(0, 1, null), null, size ? new SizeAxis(0, 1, 2, 12) : null, null);

        public void Dispose()
        {
            X.Dispose();
            Y.Dispose();
            Values.Dispose();
            Sizes.Dispose();
            Gaps.Dispose();
        }

        private static float[] Read(string path, int count)
        {
            var values = new float[count];
            using var stream = File.OpenRead(path);
            stream.ReadExactly(System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan()));
            return values;
        }

        // The finalizer of SplitMix64, to a value from 0 to 1.
        private static double Hash(long i)
        {
            var value = ((ulong)i + 1) * 0x9E37_79B9_7F4A_7C15;
            value = (value ^ (value >> 30)) * 0xBF58_476D_1CE4_E5B9;
            value = (value ^ (value >> 27)) * 0x94D0_49BB_1331_11EB;
            return (value ^ (value >> 31)) / (double)ulong.MaxValue;
        }
    }

    /// <summary>When the last job of each stage of a build ended, from the call that asked for it.</summary>
    private sealed class Recorder
    {
        private readonly long[] _ends = new long[Enum.GetValues<PointEncodingJob>().Length];
        private long _start;

        public void Begin()
        {
            Array.Clear(_ends);
            Volatile.Write(ref _start, Stopwatch.GetTimestamp());
        }

        public void Add(PointEncodingJob job, long ticks)
        {
            var now = Stopwatch.GetTimestamp();
            ref var end = ref _ends[(int)job];
            for (var seen = Volatile.Read(ref end); seen < now; )
            {
                var was = Interlocked.CompareExchange(ref end, now, seen);
                seen = was == seen ? now : was;
            }
        }

        public string Stages()
        {
            double At(PointEncodingJob job) => Stopwatch.GetElapsedTime(_start, _ends[(int)job]).TotalSeconds;
            return string.Create(
                CultureInfo.InvariantCulture,
                $"allocate_s={At(PointEncodingJob.Allocate):F4} codes_s={At(PointEncodingJob.EndWrite) - At(PointEncodingJob.Allocate):F3} means_s={At(PointEncodingJob.EndMeanLevel) - At(PointEncodingJob.EndWrite):F3} complete_s={At(PointEncodingJob.Publish):F3}"
            );
        }
    }
}
