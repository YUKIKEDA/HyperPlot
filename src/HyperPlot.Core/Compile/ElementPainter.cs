using System.Collections.Concurrent;
using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>
/// Makes the density of a layer's elements in one view (design §5.5.3 "行 R3e3 の大きなデータの道", Issue #504 Decisions 6, 16,
/// 17, 28): for each pixel the amount of the elements, W, and the color of their mean value or the series' own color,
/// with an alpha of a · W up to W = 1 and 1 − (1 − a)^W above, a being the color's alpha. The series lie over one another
/// in their order.
/// </summary>
/// <remarks>
/// The picture is cut into strips, and each is made alone from the elements the index finds in it, so nothing depends on
/// the number of workers. A strip of many elements is cut into runs of them, whose amounts are added in order.
/// </remarks>
internal sealed class ElementPainter : PicturePainter
{
    // The pixels of a strip across its columns.
    private const int StripWidth = 64;

    // The elements read at a time, on the stack.
    private const int BlockLength = 256;

    // The elements of a run, and the most runs of one strip, which bound the memory of its amounts.
    private const long RunLength = 1L << 20;
    private const int MaxRuns = 16;

    // The workers of a picture at once: half of the processors. While a view moves, one picture follows another, and on all
    // of them the frame's own thread waits for a processor for tens of milliseconds (docs/benchmarks/r3e3-element-density.md).
    private static readonly int _most = Math.Max(1, Environment.ProcessorCount / 2);

    private readonly PlotWorkerPool _pool;
    private readonly ElementPart[] _parts;
    private readonly ElementSample?[] _samples;
    private readonly ElementSample?[]? _held;
    private readonly ColorScale? _colors;
    private readonly ConcurrentBag<AmountStrip> _strips;

    /// <summary>Initializes a new instance of the <see cref="ElementPainter"/> class, which borrows the snapshots until its picture ends.</summary>
    /// <param name="pool">The pool.</param>
    /// <param name="parts">The series, in the order they are drawn.</param>
    /// <param name="colors">The scale that colors the values, which nothing else reads, or <see langword="null"/> for the series' own colors.</param>
    /// <param name="strips">The work areas, which the next picture takes again.</param>
    /// <param name="held">Where the samples of the series stay for the next picture of the same rows, or <see langword="null"/> to hold none.</param>
    public ElementPainter(
        PlotWorkerPool pool,
        ElementPart[] parts,
        ColorScale? colors,
        ConcurrentBag<AmountStrip> strips,
        ElementSample?[]? held = null
    )
    {
        (_pool, _parts, _colors, _strips, _held) = (pool, parts, colors, strips, held);
        _samples = new ElementSample?[parts.Length];
        foreach (ref readonly var part in parts.AsSpan())
        {
            _ = part.Snapshot?.TryAddReference();
        }
    }

    /// <inheritdoc />
    public override bool HasValues => _colors is not null;

    /// <inheritdoc />
    public override bool ReadsColumns => _parts.Any(static p => p.Snapshot is null);

    /// <inheritdoc />
    public override async Task Paint(ViewPicture picture)
    {
        try
        {
            await ReadSamples(picture.View).ConfigureAwait(false);

            // u is the axis across the strips: that of x, unless the segments run longer along it than along y.
            var swapped = false;
            await _pool.RunChunks(1, _ => swapped = RunsAlongX(picture.View), first: true).ConfigureAwait(false);
            var (width, height) = swapped ? (picture.View.Across.Size, picture.View.Along.Size) : (picture.View.Along.Size, picture.View.Across.Size);
            var strips = new Strip[(width + StripWidth - 1) / StripWidth];
            await _pool
                .RunChunks(
                    strips.Length,
                    at =>
                    {
                        var u = at * StripWidth;
                        strips[at] = Find(picture, u, Math.Min(StripWidth, width - u), height, swapped);
                    },
                    first: true,
                    most: _most
                )
                .ConfigureAwait(false);

            // The runs of the strips, one list for the workers to take in order.
            var runs = new List<(Strip Strip, int Run)>();
            foreach (var strip in strips)
            {
                for (var run = 0; run < strip.Runs; run++)
                {
                    runs.Add((strip, run));
                }
            }

            await _pool.RunChunks(runs.Count, at => Make(picture, runs[at].Strip, runs[at].Run), first: true, most: _most).ConfigureAwait(false);
        }
        finally
        {
            foreach (var part in _parts)
            {
                part.Snapshot?.Release();
            }
        }
    }

    // The amount of one element of a series: a sample's stands for many.
    private double WeightOf(int part) => (_parts[part].Form == ElementForm.Rect ? 1 : _parts[part].Stroke) * (_samples[part]?.Weight ?? 1);

    private (long X, long Y) OriginsOf(int part, in PictureView view) =>
        _parts[part].Snapshot is { } snapshot
            ? (snapshot.XRange.Origin, snapshot.YRange.Origin)
            : (view.Along.Domain.Origin, view.Across.Domain.Origin);

    private Task ReadSamples(PictureView view)
    {
        var all = 0.0;
        foreach (var part in _parts)
        {
            all += part.Snapshot is null ? RowsOf(part.Input) : 0;
        }

        return all == 0
            ? Task.CompletedTask
            : _pool.RunChunks(
                _parts.Length,
                at =>
                {
                    if (_parts[at] is { Snapshot: null } part && !IsCanceled)
                    {
                        var origins = OriginsOf(at, view);
                        var sample = _held?[at];
                        if (sample is null || !sample.Holds(part, origins))
                        {
                            sample = new ElementSample(part, RowsOf(part.Input) / all, origins);
                            sample.Read();
                            if (_held is not null)
                            {
                                _held[at] = sample;
                            }
                        }

                        _samples[at] = sample;
                    }
                },
                first: true,
                most: _most
            );
    }

    private static double RowsOf(in ElementIndexInput input)
    {
        var length = (input.X0.Column ?? input.Y0.Column)!.Length;
        return Math.Max(0, input.Rows.EndIn(length) - input.Rows.Start);
    }

    // Whether the segments' lengths along x sum to more than along y, by a sample at equal steps.
    private bool RunsAlongX(in PictureView view)
    {
        const int Blocks = 64;
        const int Length = 16;
        Span<double> edges = stackalloc double[4 * Length];
        var (along, across) = (0.0, 0.0);
        for (var at = 0; at < _parts.Length; at++)
        {
            var part = _parts[at];
            if (part.Form != ElementForm.Line)
            {
                along += part.Form == ElementForm.RuleAtY ? 1 : 0;
                continue;
            }

            var (x, y) = OriginsOf(at, view);
            var lines = part.LinesIn(view, x, y);
            var count = part.Snapshot?.ElementCount ?? _samples[at]?.Count ?? 0;
            for (var block = 0; block < Blocks && count >= Length; block++)
            {
                Read(at, (long)((double)block / Blocks * (count - Length)), Length, edges);
                for (var i = 0; i < Length; i++)
                {
                    var (dx, dy) = (
                        Math.Abs((edges[(2 * Length) + i] - edges[i]) * lines.SlopeX),
                        Math.Abs((edges[(3 * Length) + i] - edges[Length + i]) * lines.SlopeY)
                    );
                    (along, across) = (along + (double.IsFinite(dx) ? dx : 0), across + (double.IsFinite(dy) ? dy : 0));
                }
            }
        }

        return along > across;
    }

    // Reads the edges of a run of a series' elements: x0, y0, x1, y1, as many of each.
    private void Read(int part, long first, int count, Span<double> edges)
    {
        var x0 = edges[..count];
        var y0 = edges.Slice(count, count);
        var x1 = edges.Slice(2 * count, count);
        var y1 = edges.Slice(3 * count, count);
        if (_parts[part].Snapshot is { } snapshot)
        {
            snapshot.ReadElements(first, x0, y0, x1, y1);
        }
        else
        {
            _samples[part]!.ReadElements(first, x0, y0, x1, y1);
        }
    }

    // Finds the elements of a strip, and how many runs make it.
    private Strip Find(ViewPicture picture, int u, int width, int height, bool swapped)
    {
        var strip = new Strip(u, width, height, swapped, new ElementRange[_parts.Length][]);
        var elements = 0L;
        for (var at = 0; at < _parts.Length && !IsCanceled; at++)
        {
            strip.Ranges[at] =
                _parts[at].Snapshot is { } snapshot ? RangesIn(snapshot, _parts[at], picture.View, strip)
                : _samples[at] is { Count: > 0 } sample ? [new ElementRange(0, sample.Count, false)]
                : [];
            foreach (var range in strip.Ranges[at])
            {
                elements += range.Count;
            }
        }

        // A run ends with its series, so that a series' amounts are made before the next one lies over them.
        var length = Math.Max(RunLength, (elements / MaxRuns) + 1);
        for (var at = 0; at < _parts.Length; at++)
        {
            var count = 0L;
            foreach (var range in strip.Ranges[at] ?? [])
            {
                count += range.Count;
            }

            strip.PartRuns[at] = (int)((count + length - 1) / length);
        }

        strip.Length = length;
        strip.Split = elements > length;
        strip.Runs = strip.Split ? strip.PartRuns.Sum() : 1;
        strip.Amounts = new AmountStrip?[strip.Split ? strip.Runs : 0];
        strip.Left = strip.Runs;
        return strip;
    }

    private static ElementRange[] RangesIn(ElementSnapshot snapshot, in ElementPart part, in PictureView view, Strip strip)
    {
        var rect = strip.Swapped
            ? part.RectOf(view, 0, view.Along.Size, strip.U, strip.U + strip.Width)
            : part.RectOf(view, strip.U, strip.U + strip.Width, 0, view.Across.Size);
        var ranges = new ElementRange[64];
        while (true)
        {
            var found = snapshot.CountAtMost(rect, 0, 0, long.MaxValue, ranges);
            if (found.Ranges <= ranges.Length)
            {
                return ranges[..found.Ranges];
            }

            ranges = new ElementRange[found.Ranges];
        }
    }

    // Makes one run of a strip. The worker that ends the strip's last run colors its pixels.
    private void Make(ViewPicture picture, Strip strip, int run)
    {
        if (IsCanceled)
        {
            return;
        }

        if (!strip.Split)
        {
            var amounts = Rent();
            for (var part = 0; part < _parts.Length; part++)
            {
                amounts.Start(strip.Width, strip.Height, _colors is not null);
                Sum(picture.View, strip, part, 0, long.MaxValue, amounts);
                Paint(picture, strip, part, amounts, isFirst: part == 0);
            }

            _strips.Add(amounts);
            return;
        }

        var (at, first) = (0, run);
        while (first >= strip.PartRuns[at])
        {
            first -= strip.PartRuns[at++];
        }

        var own = Rent();
        own.Start(strip.Width, strip.Height, _colors is not null);
        Sum(picture.View, strip, at, first * strip.Length, strip.Length, own);
        strip.Amounts[run] = own;
        if (Interlocked.Decrement(ref strip.Left) > 0)
        {
            return;
        }

        // Every run of the strip has ended: their amounts are added in the order of the runs, whichever worker made them.
        var next = 0;
        for (var part = 0; part < _parts.Length; part++)
        {
            var sum = strip.PartRuns[part] > 0 ? strip.Amounts[next]! : Rent();
            if (strip.PartRuns[part] == 0)
            {
                sum.Start(strip.Width, strip.Height, _colors is not null);
            }

            for (var other = 1; other < strip.PartRuns[part]; other++)
            {
                sum.Add(strip.Amounts[next + other]!);
                _strips.Add(strip.Amounts[next + other]!);
            }

            next += strip.PartRuns[part];
            Paint(picture, strip, part, sum, isFirst: part == 0);
            _strips.Add(sum);
        }
    }

    private AmountStrip Rent() => _strips.TryTake(out var strip) ? strip : new AmountStrip();

    // Adds the amounts of the elements of a series from one of the strip's elements on.
    private void Sum(in PictureView view, Strip strip, int part, long skip, long count, AmountStrip amounts)
    {
        var (originX, originY) = OriginsOf(part, view);
        var lines = _parts[part].LinesIn(view, originX, originY);
        var weight = WeightOf(part);
        Span<double> edges = stackalloc double[4 * BlockLength];
        Span<double> values = stackalloc double[BlockLength];
        foreach (var range in strip.Ranges[part])
        {
            if (skip >= range.Count)
            {
                skip -= range.Count;
                continue;
            }

            var (first, left) = (range.First + skip, Math.Min(range.Count - skip, count));
            (skip, count) = (0, count - left);
            while (left > 0 && !IsCanceled)
            {
                var length = (int)Math.Min(BlockLength, left);
                Read(part, first, length, edges);
                var block = values[..length];
                if (_colors is null)
                {
                    block.Clear();
                }
                else if (_parts[part].Snapshot is { } snapshot)
                {
                    snapshot.ReadValues(first, block);
                }
                else
                {
                    _samples[part]!.ReadValues(first, block);
                }

                Sum(strip, _parts[part].Form, lines, weight, edges, block, amounts, view);
                (first, left) = (first + length, left - length);
            }

            if (count <= 0)
            {
                return;
            }
        }
    }

    private static void Sum(
        Strip strip,
        ElementForm form,
        in PartLines lines,
        double weight,
        ReadOnlySpan<double> edges,
        ReadOnlySpan<double> values,
        AmountStrip amounts,
        in PictureView view
    )
    {
        var count = values.Length;
        var x0 = edges[..count];
        var y0 = edges.Slice(count, count);
        var x1 = edges.Slice(2 * count, count);
        var y1 = edges.Slice(3 * count, count);
        for (var i = 0; i < count; i++)
        {
            if (double.IsNaN(values[i]))
            {
                // An element whose value is NaN is not drawn (design §4.1).
                continue;
            }

            var (a0, a1) = ((lines.SlopeX * x0[i]) + lines.OffsetX, (lines.SlopeX * x1[i]) + lines.OffsetX);
            var (c0, c1) = ((lines.SlopeY * y0[i]) + lines.OffsetY, (lines.SlopeY * y1[i]) + lines.OffsetY);
            (a0, a1) = form == ElementForm.RuleAtY ? (0, view.Along.Size) : (a0, a1);
            (c0, c1) = form == ElementForm.RuleAtX ? (0, view.Across.Size) : (c0, c1);
            if (form != ElementForm.Rect)
            {
                // A line along an axis has no width to reach into the last pixel with.
                (a0, a1) = a0 == a1 ? (OnPanel(a0, view.Along.Size), OnPanel(a1, view.Along.Size)) : (a0, a1);
                (c0, c1) = c0 == c1 ? (OnPanel(c0, view.Across.Size), OnPanel(c1, view.Across.Size)) : (c0, c1);
            }

            if (strip.Swapped)
            {
                (a0, a1, c0, c1) = (c0, c1, a0, a1);
            }

            if (form == ElementForm.Rect)
            {
                amounts.AddRect(a0 - strip.U, c0, a1 - strip.U, c1, weight, values[i]);
            }
            else
            {
                amounts.AddLine(a0 - strip.U, c0, a1 - strip.U, c1, weight, values[i]);
            }
        }
    }

    // The place of a line on the edge of the panel, where a learned domain has its least and its largest value: inside it,
    // to whichever side of the edge the pixel was rounded.
    private static double OnPanel(double pixel, int size)
    {
        const double Rounding = 1e-6;
        return pixel < 0 && pixel > -Rounding ? 0
            : pixel >= size && pixel < size + Rounding ? Math.BitDecrement((double)size)
            : pixel;
    }

    // Colors the pixels of a strip by the amounts of a series, over the series before it.
    private void Paint(ViewPicture picture, Strip strip, int part, AmountStrip amounts, bool isFirst)
    {
        amounts.Finish();
        var colors = _colors?.Copy();
        var color = _parts[part].Color;
        var (alpha, plain) = (color.A / 255.0, color);
        var down = picture.View.Flipped != strip.Swapped;
        var (pixels, series, means) = (picture.Pixels, picture.Series, picture.Values);
        for (var u = 0; u < strip.Width; u++)
        {
            var column = amounts.Amounts(u);
            var weighted = colors is null ? default : amounts.Weighted(u);
            for (var v = 0; v < column.Length; v++)
            {
                var (x, y) = down ? (v, strip.U + u) : (strip.U + u, v);
                var at = (y * picture.Width) + x;
                if (isFirst)
                {
                    (pixels[at], series[at]) = (0, ViewPicture.NoSeries);
                    if (means.Length > 0)
                    {
                        means[at] = float.NaN;
                    }
                }

                var amount = column[v];
                if (!(amount > AmountStrip.Least))
                {
                    continue;
                }

                if (colors is not null)
                {
                    var mean = weighted[v] / amount;
                    means[at] = (float)mean;
                    plain = colors.Of(mean);
                    alpha = plain.A / 255.0;
                }

                var opacity = amount <= 1 ? alpha * amount : 1 - Math.Pow(1 - alpha, amount);
                var over = RenderList.PackPremultiplied(plain with { A = (byte)Math.Round(255 * opacity) });
                pixels[at] = pixels[at] == 0 ? over : Over(pixels[at], over);
                series[at] = (ushort)part;
                picture.Mark(x, y);
            }
        }
    }

    // A premultiplied color over another one, each channel to the nearest step.
    private static uint Over(uint under, uint over)
    {
        var left = 255 - (over >> 24);
        var sum = 0u;
        for (var shift = 0; shift < 32; shift += 8)
        {
            sum |= Math.Min(255, ((over >> shift) & 255) + (((((under >> shift) & 255) * left) + 127) / 255)) << shift;
        }

        return sum;
    }

    // A strip of the picture: its pixels, the elements found in it, and the amounts of its runs.
    private sealed class Strip(int u, int width, int height, bool swapped, ElementRange[][] ranges)
    {
        public int Left;

        public int U => u;

        public int Width => width;

        public int Height => height;

        public bool Swapped => swapped;

        public ElementRange[][] Ranges => ranges;

        public int[] PartRuns { get; } = new int[ranges.Length];

        public long Length { get; set; }

        public bool Split { get; set; }

        public int Runs { get; set; }

        public AmountStrip?[] Amounts { get; set; } = [];
    }
}
