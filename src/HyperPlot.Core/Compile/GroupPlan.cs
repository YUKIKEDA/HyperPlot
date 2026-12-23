using System.Numerics;
using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>
/// A line or a step split into a series a group (design §5.5.3 "グループで分けた系列", row R3g), or a pair of a color category
/// and a group: each series is a plan of the layer's own geom over a run of rows. The rows are the layer's own when every
/// series' rows lie together, else one copy of the x, the y, and the z if there is one, in the series' order. Thousands of series so share two columns,
/// one pyramid, one table, and one node, and a series costs its points and its polyline.
/// </summary>
internal sealed class GroupPlan : LayerPlan, ISourceRows
{
    private readonly CategoricalColumn _groups;
    private readonly CategoricalColumn? _colors;
    private readonly Part[] _parts;
    private readonly KeptLines _lines = new();

    // The rows each gathered row came from, in the order of the series and then of the rows; null when nothing is gathered.
    private readonly int[]? _order;

    // Whether the series hold every row of the layer: its columns' ranges are then the series'.
    private readonly bool _whole;

    // The series' runs in the order of the rows, when a row of a missing category lies between them.
    private readonly RowRange[] _runs = [];

    // The position channels, x, y, and the z of a line in three dimensions, and, when the rows are gathered, a gather of each.
    private readonly Column[] _sources;
    private readonly OrderGather[] _gathers = [];
    private readonly long[] _gatheredVersions = [];
    private readonly DataTable? _table;
    private readonly PlotPyramid? _gatheredPyramid;

    // The gather of the sources' newer versions into the same columns, off the frame (row W1b2, Issue #297 Decision 4).
    private OrderMaking? _regather;

    public GroupPlan(LayerSpec spec, PlanBuild build, RowRange rows)
        : base(spec, rows)
    {
        _groups = (CategoricalColumn)GroupOf(spec)!.Value.Column;
        _colors = (CategoricalColumn?)spec.ColorBy?.Column;
        var (x, y) = (XOf(spec).Column, YOf(spec).Column);
        _sources = ZOf(spec) is { } z ? [x, y, z.Column] : [x, y];
        SetColumns(_colors is null ? [.. _sources, _groups] : [.. _sources, _groups, _colors]);

        var series = GroupRows.Runs(_groups, _colors, rows, build.Pool);
        if (series is null)
        {
            (_order, series) = GroupRows.Order(_groups, _colors, rows);
        }

        CheckCells(x, series.Length, build.Layer);
        if (_order is { } order)
        {
            _whole = true;
            _gathers = [.. _sources.Select(s => s.MakeOrderGather(order.Length))];
            _gatheredVersions = new long[_sources.Length];
            Gather(build.Pool);
            var table = DataTable.Create().Add("x", _gathers[0].Target).Add("y", _gathers[1].Target);
            _table = (_gathers.Length > 2 ? table.Add("z", _gathers[2].Target) : table).Build();
        }
        else
        {
            var drawn = 0L;
            foreach (var one in series)
            {
                drawn += one.Rows.End - one.Rows.Start;
            }

            _whole = drawn == rows.EndIn(_groups.Length) - rows.Start;
            if (!_whole)
            {
                _runs = [.. series.Select(s => s.Rows).OrderBy(r => r.Start)];
            }
        }

        // One node for every series: they differ in their rows alone.
        var child = Child(spec);
        _parts = new Part[series.Length];
        for (var i = 0; i < series.Length; i++)
        {
            var plan = CreateGeom(child, build, series[i].Rows);
            plan.SharedLines = _lines;
            _parts[i] = new Part(series[i].Key, plan);
        }

        if (_table is not null)
        {
            _gatheredPyramid = build.Held(_gathers[1].Target);
        }
    }

    /// <summary>Gets the number of series. Tests only.</summary>
    internal int SeriesCount => _parts.Length;

    /// <summary>Gets a value indicating whether the rows were gathered in the series' order. Tests only.</summary>
    internal bool Gathered => _order is not null;

    /// <summary>Returns the column a line or a step is split into series by, or null.</summary>
    public static ColumnRef? GroupOf(LayerSpec spec) =>
        spec switch
        {
            LineLayerSpec line => line.Group,
            StepLayerSpec step => step.Group,
            _ => null,
        };

    /// <summary>Returns the x of a line or a step.</summary>
    public static ColumnRef XOf(LayerSpec spec) => spec is StepLayerSpec step ? step.X : ((LineLayerSpec)spec).X;

    private static ColumnRef YOf(LayerSpec spec) => spec is StepLayerSpec step ? step.Y : ((LineLayerSpec)spec).Y;

    /// <summary>Passes a new node of the same columns on to the series, which share one.</summary>
    protected override void OnSpecChanged(LayerSpec before, LayerSpec after)
    {
        // A new node of the same looks (a host that builds its spec each frame) changes nothing: the series' node stands.
        if (ReferenceEquals(after, before) || SplitPlan.SameLooks(before, after))
        {
            return;
        }

        var child = Child(after);
        foreach (var part in _parts)
        {
            part.Plan.Take(child);
        }
    }

    public override LayerReadiness Poll(LayerIndexes indexes)
    {
        if (_order is not null)
        {
            PollGather(indexes);
        }

        var readiness = _regather is null ? LayerReadiness.Ready : LayerReadiness.Previous;
        var x = _order is null ? Columns[0] : _gathers[0].Target;
        if (x is not CategoricalColumn)
        {
            // The series share their x: its statistics are asked for once.
            return LayerIndexes.Join(readiness, indexes.XStats(x));
        }

        foreach (var part in _parts)
        {
            readiness = LayerIndexes.Join(readiness, part.Plan.Poll(indexes));
        }

        return readiness;
    }

    public override void AddRanges(RangeSink sink, bool ofX, DataTable data)
    {
        // The categories of x are the band's (design §4.2).
        if ((ofX && Columns[0] is CategoricalColumn) || _parts.Length == 0)
        {
            return;
        }

        if (!AddWhole(sink, ofX ? 0 : 1, ofX ? XOf(Spec) : YOf(Spec), data))
        {
            // The rows of missing categories lie between the series: they are not learned from.
            foreach (var part in _parts)
            {
                part.Plan.AddRanges(sink, ofX, data);
            }
        }
    }

    public override void AddRangesZ(RangeSink sink, DataTable data)
    {
        if (ZOf(Spec) is { } z && _parts.Length > 0 && !AddWhole(sink, 2, z, data))
        {
            foreach (var part in _parts)
            {
                part.Plan.AddRangesZ(sink, data);
            }
        }
    }

    /// <summary>Adds the range of a position channel as one column, when the series hold all its rows or the gathered ones; returns whether they do.</summary>
    private bool AddWhole(RangeSink sink, int channel, ColumnRef reference, DataTable data)
    {
        if (_order is not null)
        {
            sink.AddColumn(_gathers[channel].Target, data.GetName(reference.Index));
        }
        else if (_whole)
        {
            AddColumn(sink, reference.Column, data.GetName(reference.Index));
        }

        return _order is not null || _whole;
    }

    public override void Record(RecordContext context)
    {
        _lines.Clear();
        foreach (var part in _parts)
        {
            part.Plan.SeriesColor = _colors is null ? SeriesColor : Colors!.Palette.Series(part.Key / _groups.CategoryCount);
            part.Plan.Index = Index;
            part.Plan.Record(context);
        }
    }

    /// <summary>
    /// Answers for each series, numbered by its group, or by its color category times the groups plus its group (design §6.3,
    /// row R3g). A gathered row is taken back to the row it came from.
    /// </summary>
    internal override void Hit(ref HitScan scan)
    {
        var (base0, width, from) = (scan.SeriesBase, scan.SeriesWidth, scan.Found);
        scan.SeriesWidth = 1;
        foreach (var part in _parts)
        {
            scan.SeriesBase = part.Key;
            part.Plan.Hit(ref scan);
        }

        // Once, after every series: a layer that answers with its nearest hit alone takes the place of a hit it had.
        if (_order is not null)
        {
            scan.Remap(from, this, 0);
        }

        (scan.SeriesBase, scan.SeriesWidth) = (base0, width);
    }

    internal override Color HitColor(int series) => PlanOf(series)?.HitColor(0) ?? SeriesColor;

    internal override (string? Color, string? Group) HitNames(int series) =>
        (_colors?.Categories[series / _groups.CategoryCount], _groups.Categories[series % _groups.CategoryCount]);

    internal override double HitAlong(in GeomFrame.Axis x, in Interaction.SeriesHit hit) =>
        PlanOf(hit.Series)?.HitAlong(x, hit) ?? base.HitAlong(x, hit);

    /// <summary>
    /// Answers with the layer's rows the series hold in the selection (row R3g). An x range is searched in each series, whose x
    /// does not decrease; any other selection reads the rows once, not once a series.
    /// </summary>
    internal override ValueTask<Interaction.RowSelection> SelectRows(SelectionQuery query)
    {
        // A layer in three dimensions has no rows in a selection of the plane.
        if (_sources.Length > 2)
        {
            return base.SelectRows(query);
        }

        var parts = new List<(Task<Interaction.RowSelection>, (ISourceRows, int)?)>();
        if (query.Selection.Kind == Interaction.SelectionKind.XRange && Columns[0] is not CategoricalColumn)
        {
            foreach (var part in _parts)
            {
                parts.Add((part.Plan.SelectRows(query).AsTask(), _order is null ? null : (this, part.Key)));
            }
        }
        else if (_parts.Length > 0)
        {
            var shape = _order is null
                ? new SelectionShape(ShapeKind.Point, Columns[0], null, Columns[1], Rows, Sorted: false)
                : new SelectionShape(ShapeKind.Point, _gathers[0].Target, null, _gathers[1].Target, RowRange.All, Sorted: false);
            parts.Add((query.Select(shape).AsTask(), _order is null && _whole ? null : (this, 0)));
        }

        return SelectionQuery.Union(parts, query.Derived);
    }

    internal override void Highlight(RenderList list) => _lines.Draw(list);

    /// <summary>Gets the number of the layer's rows: a set of them has a bit a row.</summary>
    long ISourceRows.SourceCount => _groups.Length;

    /// <summary>Returns the row a gathered row came from: the rows are numbered through all series, so the key says nothing more.</summary>
    long ISourceRows.SourceRow(int key, long gathered) => _order![gathered];

    /// <summary>
    /// Sets the bits of the layer's rows: those the gathered rows came from, or, when nothing is gathered, those of the runs
    /// that lie in a series.
    /// </summary>
    void ISourceRows.MarkSourceRows(int key, IEnumerable<(long Start, long End)> gathered, ulong[] bits)
    {
        var at = 0;
        foreach (var (start, end) in gathered)
        {
            if (_order is { } order)
            {
                for (var i = start; i < end; i++)
                {
                    bits[order[i] >> 6] |= 1UL << (order[i] & 63);
                }

                continue;
            }

            while (at < _runs.Length && _runs[at].End <= start)
            {
                at++;
            }

            for (var r = at; r < _runs.Length && _runs[r].Start < end; r++)
            {
                Interaction.RowSelection.SetRun(bits, Math.Max(start, _runs[r].Start), Math.Min(end, _runs[r].End));
            }
        }
    }

    public override void Release()
    {
        foreach (var part in _parts)
        {
            part.Plan.Release();
        }

        // A gather that still writes the columns frees them when it ends (row W1b2): nothing waits for it.
        if (_regather is { } regather)
        {
            regather.Abandon();
            return;
        }

        DisposeGathers();
    }

    private void DisposeGathers()
    {
        foreach (var gather in _gathers)
        {
            gather.Dispose();
        }
    }

    /// <summary>
    /// Gathers the rows again when a position column has a new version: at once when the calls wait, else off the frame, which
    /// draws what the columns hold meanwhile (Issue #297 Decision 4).
    /// </summary>
    private void PollGather(LayerIndexes indexes)
    {
        if (_regather is { IsDone: true } done)
        {
            _regather = null;
            if (done.Error is { } error)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
            }

            Invalidate();
        }

        var changed = false;
        for (var i = 0; i < _sources.Length; i++)
        {
            changed |= _sources[i].Version != _gatheredVersions[i];
        }

        if (changed && _regather is null)
        {
            if (indexes.Waits || indexes.Makings is null)
            {
                Gather(indexes.Pool);
                Invalidate();
            }
            else
            {
                ReadSourceVersions();
                _regather = new OrderMaking(this, indexes.Pool);
                indexes.Makings.Post(_regather);
            }
        }

        if (_gatheredPyramid is { } pyramid)
        {
            _ = indexes.Complete(pyramid);
        }
    }

    private void Invalidate()
    {
        foreach (var gather in _gathers)
        {
            gather.Invalidate();
        }
    }

    private void Gather(PlotWorkerPool pool)
    {
        ReadSourceVersions();
        Write(pool);
    }

    private void ReadSourceVersions()
    {
        for (var i = 0; i < _sources.Length; i++)
        {
            _gatheredVersions[i] = _sources[i].Version;
        }
    }

    /// <summary>Writes the gathered columns from the sources' current values: a pass of the workers over the gathered chunks.</summary>
    private void Write(PlotWorkerPool pool)
    {
        var (gathers, order) = (_gathers, _order!);
        pool.RunChunks(gathers[0].Target.ChunkCount, chunk =>
            {
                foreach (var gather in gathers)
                {
                    gather.Write(chunk, order);
                }
            })
            .GetAwaiter()
            .GetResult();
    }

    /// <summary>Returns the node of the series: the layer's without its splits, over the gathered columns when there are any.</summary>
    private LayerSpec Child(LayerSpec spec)
    {
        var (x, y) = _table is { } table ? (new ColumnRef(table, 0), new ColumnRef(table, 1)) : (XOf(spec), YOf(spec));
        return spec is StepLayerSpec step
            ? step with
            {
                X = x,
                Y = y,
                ColorBy = null,
                Group = null,
            }
            : (LineLayerSpec)spec with
            {
                X = x,
                Y = y,
                Z = ZOf(spec) is { } z
                    ? _table is { } gathered
                        ? new ColumnRef(gathered, 2)
                        : z
                    : null,
                ColorBy = null,
                Group = null,
            };
    }

    /// <summary>Returns the plan of a series by its number, or null; the series are in the order of their numbers.</summary>
    private LayerPlan? PlanOf(int series)
    {
        var (low, high) = (0, _parts.Length - 1);
        while (low <= high)
        {
            var middle = (low + high) >>> 1;
            if (_parts[middle].Key == series)
            {
                return _parts[middle].Plan;
            }

            (low, high) = _parts[middle].Key < series ? (middle + 1, high) : (low, middle - 1);
        }

        return null;
    }

    /// <summary>
    /// Throws when the cells of the series over a categorical x pass the limit of a color split's (design §5.5.3, row G7c):
    /// each series keeps a cell a category of x. Only the series that have rows count.
    /// </summary>
    private static void CheckCells(Column x, int series, int layer)
    {
        if (x is CategoricalColumn categories && (long)categories.CategoryCount * series > MaxCategoryCells)
        {
            throw new ArgumentException(
                $"Layer {layer} splits {categories.CategoryCount} categories of x into {series} series by its Group; the cells of lines and steps over categories hold at most {MaxCategoryCells} (2^24) of them (design §5.5.3)."
            );
        }
    }

    /// <summary>The gather of the sources' newer versions into the same columns, on the store's queue (row W1b2).</summary>
    private sealed class OrderMaking(GroupPlan plan, PlotWorkerPool pool) : Making
    {
        protected override void Work() => plan.Write(pool);

        // An abandoned gather's layer was released: the columns go once it no longer writes them.
        protected override void Free() => plan.DisposeGathers();
    }

    /// <summary>One series: its number, and its plan.</summary>
    private readonly record struct Part(int Key, LayerPlan Plan);
}

/// <summary>
/// Finds the series of a grouped layer's rows (design §5.5.3, row R3g). The memory follows the rows and the series that have
/// some, never the product of the color categories, the groups, and the chunks.
/// </summary>
internal static class GroupRows
{
    // How many runs a chunk finds before it adds them to the shared count: often enough to stop early on mixed rows.
    private const int CountEvery = 1024;

    /// <summary>
    /// Returns the series when the rows of each lie together, in the order of their numbers, else null. Mixed rows are given up
    /// as soon as there are more runs than there can be series, a few rows into the pass.
    /// </summary>
    public static Series[]? Runs(CategoricalColumn groups, CategoricalColumn? colors, RowRange rows, PlotWorkerPool pool)
    {
        var (firstChunk, endChunk) = StatWork.ChunksOf(groups, rows);
        var chunks = endChunk - firstChunk;
        var most = (long)groups.CategoryCount * (colors?.CategoryCount ?? 1);

        // A series that lies over a chunk's end is a run in each of the two.
        var limit = most + chunks;
        var found = new List<Series>[chunks];
        var total = 0L;
        pool.RunChunks(chunks, at =>
            {
                var chunk = firstChunk + at;
                var runs = found[at] = [];
                var (low, high) = StatWork.PartOf(groups, chunk, rows);
                var codes = groups.GetCodes(chunk);
                var tints = colors is null ? default : colors.GetCodes(chunk);
                var start = (long)chunk << Column.ChunkShift;
                var (key, first) = (-1, low);
                for (var i = low; i < high; i++)
                {
                    var next = KeyOf(codes[i], colors is null ? 0 : tints[i], groups.CategoryCount);
                    if (next == key)
                    {
                        continue;
                    }

                    if (!Close(i))
                    {
                        return;
                    }

                    (key, first) = (next, i);
                }

                _ = Close(high);

                // Keeps the run that ends here; returns whether there may still be a run a series.
                bool Close(int end)
                {
                    if (key < 0)
                    {
                        return true;
                    }

                    runs.Add(new Series(key, new RowRange(start + first, start + end)));
                    return runs.Count % CountEvery != 0 || Interlocked.Add(ref total, CountEvery) <= limit;
                }
            })
            .GetAwaiter()
            .GetResult();
        if (Volatile.Read(ref total) > limit)
        {
            return null;
        }

        var series = new List<Series>();
        foreach (var runs in found)
        {
            foreach (var run in runs)
            {
                if (series.Count > 0 && series[^1] is var last && last.Key == run.Key && last.Rows.End == run.Rows.Start)
                {
                    series[^1] = new Series(run.Key, new RowRange(last.Rows.Start, run.Rows.End));
                }
                else
                {
                    series.Add(run);
                }
            }
        }

        series.Sort((a, b) => a.Key.CompareTo(b.Key));
        for (var i = 1; i < series.Count; i++)
        {
            if (series[i].Key == series[i - 1].Key)
            {
                return null;
            }
        }

        return [.. series];
    }

    /// <summary>
    /// Returns the rows in the order of the series and then of the rows, and each series' run of that order: a counting sort by
    /// the group, then one by the color, each stable. One thread, so that the workers stay with the frames.
    /// </summary>
    public static (int[] Order, Series[] Series) Order(CategoricalColumn groups, CategoricalColumn? colors, RowRange rows)
    {
        var (start, end) = (rows.Start, rows.EndIn(groups.Length));
        var counts = new int[groups.CategoryCount + 1];
        for (var row = start; row < end; row++)
        {
            if (KeyOf(groups.GetCode(row), colors?.GetCode(row) ?? 0, groups.CategoryCount) >= 0)
            {
                counts[groups.GetCode(row) + 1]++;
            }
        }

        Sum(counts);
        var order = new int[counts[^1]];
        for (var row = start; row < end; row++)
        {
            if (KeyOf(groups.GetCode(row), colors?.GetCode(row) ?? 0, groups.CategoryCount) >= 0)
            {
                order[counts[groups.GetCode(row)]++] = (int)row;
            }
        }

        if (colors is not null)
        {
            var places = new int[colors.CategoryCount + 1];
            foreach (var row in order)
            {
                places[colors.GetCode(row) + 1]++;
            }

            Sum(places);
            var sorted = new int[order.Length];
            foreach (var row in order)
            {
                sorted[places[colors.GetCode(row)]++] = row;
            }

            order = sorted;
        }

        var series = new List<Series>();
        var (key, first) = (-1, 0);
        for (var i = 0; i <= order.Length; i++)
        {
            var next = i < order.Length ? KeyOf(groups.GetCode(order[i]), colors?.GetCode(order[i]) ?? 0, groups.CategoryCount) : -1;
            if (next == key)
            {
                continue;
            }

            if (key >= 0)
            {
                series.Add(new Series(key, new RowRange(first, i)));
            }

            (key, first) = (next, i);
        }

        return (order, [.. series]);
    }

    /// <summary>Returns the number of a row's series, or −1 when its group or its color is missing. The compile checked that the products fit.</summary>
    private static int KeyOf(int group, int color, int groups) => group < 0 || color < 0 ? -1 : (color * groups) + group;

    /// <summary>Turns the counts at 1 + c into the first place of c.</summary>
    private static void Sum(int[] counts)
    {
        for (var c = 1; c < counts.Length; c++)
        {
            counts[c] += counts[c - 1];
        }
    }

    /// <summary>One series: its number, and its run of rows.</summary>
    internal readonly record struct Series(int Key, RowRange Rows);
}

/// <summary>
/// A column's values in an order of its rows, in one column of memory of its own (design §5.5.3, row R3g). A new version of the
/// source is written again into the same column, which is then invalidated.
/// </summary>
internal abstract class OrderGather : IDisposable
{
    /// <summary>Gets the column written.</summary>
    public abstract Column Target { get; }

    /// <summary>Writes one chunk of the column: each value the source's at the row the order names.</summary>
    public abstract void Write(int chunk, int[] order);

    /// <summary>Invalidates the column after its chunks were written.</summary>
    public abstract void Invalidate();

    public abstract void Dispose();

    /// <summary>The values of a stored column, or of an evenly spaced one, as <typeparamref name="T"/>.</summary>
    internal abstract class Values<T> : OrderGather
        where T : unmanaged, INumber<T>
    {
        private readonly NativeColumnStorage<T> _storage;
        private readonly Column<T> _column;

        protected Values(int count) => (_storage, _column) = Make(count);

        public override Column Target => _column;

        public override void Write(int chunk, int[] order)
        {
            var target = _storage.GetWritableChunk(chunk, _column.GetChunkLength(chunk));
            Read(order.AsSpan((int)((long)chunk << Column.ChunkShift), target.Length), target);
        }

        public override void Invalidate() => _column.Invalidate();

        public override void Dispose() => _column.Dispose();

        protected abstract void Read(ReadOnlySpan<int> rows, Span<T> values);

        private static (NativeColumnStorage<T> Storage, Column<T> Column) Make(int count)
        {
            var storage = new NativeColumnStorage<T>(count);
            return (storage, new Column<T>(storage, count));
        }
    }

    internal sealed class Stored<T>(Column<T> source, int count) : Values<T>(count)
        where T : unmanaged, INumber<T>
    {
        protected override void Read(ReadOnlySpan<int> rows, Span<T> values)
        {
            for (var i = 0; i < rows.Length; i++)
            {
                values[i] = source.GetValue(rows[i]);
            }
        }
    }

    internal sealed class Uniform<T>(UniformColumn source, int count) : Values<T>(count)
        where T : unmanaged, INumber<T>
    {
        protected override void Read(ReadOnlySpan<int> rows, Span<T> values)
        {
            for (var i = 0; i < rows.Length; i++)
            {
                // An integer column's values are exact longs; a floating one's are its doubles (design §3.1).
                values[i] = source.IsInteger ? T.CreateTruncating(source.IntegerAt(rows[i])) : T.CreateTruncating(source.GetValue(rows[i]));
            }
        }
    }

    internal sealed class Categories : OrderGather
    {
        private readonly CategoricalColumn _source;
        private readonly int[] _codes;
        private readonly CategoricalColumn _column;

        public Categories(CategoricalColumn source, int count)
        {
            (_source, _codes) = (source, new int[count]);
            _column = source.WithCodes(_codes);
        }

        public override Column Target => _column;

        public override void Write(int chunk, int[] order)
        {
            var start = (int)((long)chunk << Column.ChunkShift);
            var end = start + _column.GetChunkLength(chunk);
            for (var i = start; i < end; i++)
            {
                _codes[i] = _source.GetCode(order[i]);
            }
        }

        // Categories never change: nothing to invalidate or free.
        public override void Invalidate() { }

        public override void Dispose() { }
    }
}
