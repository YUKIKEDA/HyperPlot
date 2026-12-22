using System.Runtime.InteropServices;

namespace HyperPlot;

/// <summary>
/// One edge of the elements of an <see cref="ElementIndex"/>, or their color values, as the build reads it from the columns
/// and the queries read it from the copy (design §3.4 "要素の索引"). Both give the same differences from an origin.
/// </summary>
/// <remarks>
/// An edge without a transform is stored in its column's type, before its offset is added, so that the two sides of a bar
/// share one region. An edge with a transform is stored as the transformed value, a <see cref="float"/> for a column of
/// <see cref="float"/> and a <see cref="double"/> otherwise, as the point index does. A uniform column without a transform is
/// computed from the element's row, and an edge at one value is a constant: neither takes room in the copy.
/// </remarks>
internal sealed class ElementLane
{
    /// <summary>The region of a lane that takes no room in the copy.</summary>
    public const int NoRegion = -1;

    private readonly Column? _column;
    private readonly UniformColumn? _uniform;
    private readonly double _offset;
    private readonly IScale? _transform;

    // The transformed value of an edge at one value.
    private readonly double _constant;

    /// <summary>Initializes a new instance of the <see cref="ElementLane"/> class.</summary>
    /// <param name="edge">The edge.</param>
    /// <param name="transform">The transform of its axis, or <see langword="null"/>.</param>
    public ElementLane(ElementEdge edge, IScale? transform)
    {
        _column = edge.Column;
        _offset = edge.Offset;
        _transform = transform;
        if (_column is null)
        {
            Span<double> value = [edge.Offset];
            transform?.Forward(value, value);
            _constant = value[0];
        }
        else if (transform is not null)
        {
            Kind = _column.StoredKind == StoredKind.Single ? StoredKind.Single : StoredKind.Double;
        }
        else if (_column is UniformColumn uniform)
        {
            _uniform = uniform;
        }
        else
        {
            Kind = _column.StoredKind;
        }
    }

    /// <summary>Gets the type of the values in the copy, or <see cref="StoredKind.None"/> for a lane without a region.</summary>
    public StoredKind Kind { get; }

    /// <summary>Gets the bytes of one value in the copy.</summary>
    public int Width => WidthOf(Kind);

    /// <summary>Gets the lane's region of the copy, or <see cref="NoRegion"/>.</summary>
    public int Region { get; private set; } = NoRegion;

    /// <summary>Gets a value indicating whether the lane writes its region. A lane that shares a region of another one does not.</summary>
    public bool Writes { get; private set; }

    /// <summary>Gets a value indicating whether the values are computed from the elements' rows.</summary>
    public bool NeedsRows => _uniform is not null;

    /// <summary>Gets a value indicating whether the differences are exact for an integer origin: the lane holds integers and has no transform.</summary>
    public bool IsInteger => Kind is StoredKind.Byte or StoredKind.Int32 or StoredKind.Int64 || _uniform is { IsInteger: true };

    /// <summary>Gives the lane a region: the region of a lane before it that stores the same values, or the next one.</summary>
    /// <param name="before">The lanes before it.</param>
    /// <param name="regions">The number of regions so far, which grows when the lane takes a new one.</param>
    public void TakeRegion(ReadOnlySpan<ElementLane> before, ref int regions)
    {
        if (Kind == StoredKind.None)
        {
            return;
        }

        foreach (var other in before)
        {
            // Without a transform the values are stored before the offset is added.
            if (
                other.Kind != StoredKind.None
                && ReferenceEquals(other._column, _column)
                && ReferenceEquals(other._transform, _transform)
                && (_transform is null || other._offset == _offset)
            )
            {
                Region = other.Region;
                return;
            }
        }

        Region = regions++;
        Writes = true;
    }

    /// <summary>Reads the differences of a run of rows from the column: the values that the copy will answer.</summary>
    /// <param name="row">The first row. The run lies in one chunk.</param>
    /// <param name="origin">The origin of the axis.</param>
    /// <param name="destination">Where the differences go.</param>
    public void ReadRows(long row, long origin, Span<double> destination)
    {
        if (_column is null)
        {
            destination.Fill(_constant - origin);
            return;
        }

        var chunk = (int)(row >> Column.ChunkShift);
        var local = (int)(row & (Column.ChunkLength - 1));
        if (_transform is null)
        {
            _column.ReadChunk(chunk, local, destination, origin);
            Add(destination, _offset);
            return;
        }

        ReadTransformed(chunk, local, destination);
        Add(destination, -(double)origin);
    }

    /// <summary>Takes the finite values of a run of rows into an extent, before the offset of an edge without a transform is added.</summary>
    /// <param name="first">The first row. The run lies in one chunk.</param>
    /// <param name="count">The number of rows.</param>
    /// <param name="scratch">Room for some values.</param>
    /// <param name="extent">The extent.</param>
    public void Extend(long first, int count, Span<double> scratch, ref SpatialBuild.Extent extent)
    {
        if (_column is null)
        {
            Take(_constant, ref extent);
            return;
        }

        if (_transform is null && _column.TryGetRange(new RowRange(first, first + count), out var min, out var max))
        {
            if (min.IsInteger)
            {
                extent.Low = Math.Min(extent.Low, min.Integer);
                extent.High = Math.Max(extent.High, max.Integer);
                return;
            }

            // An infinity at either end hides the finite values next to it: such a run is scanned.
            if (double.IsFinite(min.Value) && double.IsFinite(max.Value))
            {
                Take(min.Value, ref extent);
                Take(max.Value, ref extent);
                return;
            }
        }

        while (count > 0)
        {
            var values = scratch[..Math.Min(count, scratch.Length)];
            var chunk = (int)(first >> Column.ChunkShift);
            var local = (int)(first & (Column.ChunkLength - 1));
            if (_transform is null)
            {
                _column.ReadChunk(chunk, local, values, 0);
            }
            else
            {
                ReadTransformed(chunk, local, values);
            }

            foreach (var value in values)
            {
                if (double.IsFinite(value))
                {
                    Take(value, ref extent);
                }
            }

            first += values.Length;
            count -= values.Length;
        }
    }

    /// <summary>Returns the differences that the ends of the lane's extent have from an origin, as <see cref="ReadRows"/> computes them.</summary>
    /// <param name="extent">The extent, which holds a value.</param>
    /// <param name="origin">The origin.</param>
    /// <returns>The least and the greatest difference.</returns>
    public (double Low, double High) EndsOf(in SpatialBuild.Extent extent, long origin)
    {
        var offset = _column is null || _transform is not null ? 0 : _offset;
        return extent.Low <= extent.High
            ? (ScaleSpace.Difference(extent.Low, origin) + offset, ScaleSpace.Difference(extent.High, origin) + offset)
            : (extent.Least - origin + offset, extent.Greatest - origin + offset);
    }

    /// <summary>Writes elements of a run of rows to their places in the lane's region.</summary>
    /// <param name="row">The first row of the run.</param>
    /// <param name="count">The number of rows, which lie in one chunk.</param>
    /// <param name="order">The elements to write, as rows of the run.</param>
    /// <param name="places">The place of each element.</param>
    /// <param name="copy">The copy.</param>
    /// <param name="scratch">Room for as many values as there are rows.</param>
    public void Write(long row, int count, ReadOnlySpan<int> order, ReadOnlySpan<ulong> places, SpatialCopy copy, Span<double> scratch)
    {
        var chunk = (int)(row >> Column.ChunkShift);
        var local = (int)(row & (Column.ChunkLength - 1));
        if (_transform is null)
        {
            // The bits of a value are written whatever its type, so an unsigned integer of the same width stands for it.
            var bytes = _column!.GetChunkBytes(chunk).Slice(local * Width, count * Width);
            switch (Width)
            {
                case sizeof(byte):
                    Scatter(bytes, order, places, copy.GetRegion<byte>(Region));
                    break;
                case sizeof(uint):
                    Scatter(MemoryMarshal.Cast<byte, uint>(bytes), order, places, copy.GetRegion<uint>(Region));
                    break;
                default:
                    Scatter(MemoryMarshal.Cast<byte, ulong>(bytes), order, places, copy.GetRegion<ulong>(Region));
                    break;
            }

            return;
        }

        var values = scratch[..count];
        ReadTransformed(chunk, local, values);
        if (Kind == StoredKind.Double)
        {
            Scatter<double>(values, order, places, copy.GetRegion<double>(Region));
            return;
        }

        var region = copy.GetRegion<float>(Region);
        for (var i = 0; i < order.Length; i++)
        {
            region.TryWrite(places[i], (float)values[order[i]]);
        }
    }

    /// <summary>Reads the differences of a run of the copy.</summary>
    /// <param name="copy">The copy.</param>
    /// <param name="first">The position of the first element.</param>
    /// <param name="rows">The rows of the elements when <see cref="NeedsRows"/>, else nothing.</param>
    /// <param name="origin">The origin of the axis.</param>
    /// <param name="destination">Where the differences go.</param>
    public void ReadCopy(SpatialCopy copy, long first, ReadOnlySpan<long> rows, long origin, Span<double> destination)
    {
        if (_column is null)
        {
            destination.Fill(_constant - origin);
            return;
        }

        if (_uniform is { } uniform)
        {
            for (var i = 0; i < destination.Length; i++)
            {
                destination[i] = uniform.DifferenceAt(rows[i], origin);
            }
        }
        else
        {
            switch (Kind)
            {
                case StoredKind.Byte:
                    Differences(copy.GetRegion<byte>(Region).Read(first, destination.Length), origin, destination);
                    break;
                case StoredKind.Int32:
                    Differences(copy.GetRegion<int>(Region).Read(first, destination.Length), origin, destination);
                    break;
                case StoredKind.Int64:
                    Differences(copy.GetRegion<long>(Region).Read(first, destination.Length), origin, destination);
                    break;
                case StoredKind.Single:
                    Differences(copy.GetRegion<float>(Region).Read(first, destination.Length), origin, destination);
                    break;
                default:
                    Differences(copy.GetRegion<double>(Region).Read(first, destination.Length), origin, destination);
                    break;
            }
        }

        if (_transform is null)
        {
            Add(destination, _offset);
        }
    }

    private static int WidthOf(StoredKind kind) =>
        kind switch
        {
            StoredKind.None => 0,
            StoredKind.Byte => sizeof(byte),
            StoredKind.Int32 or StoredKind.Single => sizeof(uint),
            _ => sizeof(ulong),
        };

    private static void Take(double value, ref SpatialBuild.Extent extent)
    {
        extent.Least = Math.Min(extent.Least, value);
        extent.Greatest = Math.Max(extent.Greatest, value);
    }

    private static void Add(Span<double> values, double offset)
    {
        if (offset == 0)
        {
            return;
        }

        for (var i = 0; i < values.Length; i++)
        {
            values[i] += offset;
        }
    }

    private static void Differences<T>(ReadOnlySpan<T> values, long origin, Span<double> destination)
        where T : unmanaged, System.Numerics.INumber<T>
    {
        for (var i = 0; i < values.Length; i++)
        {
            destination[i] = ScaleSpace.Difference(values[i], origin);
        }
    }

    private static void Scatter<T>(ReadOnlySpan<T> values, ReadOnlySpan<int> order, ReadOnlySpan<ulong> places, SpatialCopy.Region<T> region)
        where T : unmanaged
    {
        places = places[..order.Length];
        for (var i = 0; i < order.Length; i++)
        {
            region.TryWrite(places[i], values[order[i]]);
        }
    }

    // The values of the scale space, rounded to the stored type: a value may round to an infinity of float, which the
    // index then leaves out.
    private void ReadTransformed(int chunk, int local, Span<double> destination)
    {
        _column!.ReadChunk(chunk, local, destination, 0);
        Add(destination, _offset);
        _transform!.Forward(destination, destination);
        if (Kind == StoredKind.Single)
        {
            for (var i = 0; i < destination.Length; i++)
            {
                destination[i] = (float)destination[i];
            }
        }
    }
}
