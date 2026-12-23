namespace HyperPlot;

/// <summary>
/// The positions of a surface's vertices along x or y (design §13.5, row K4), as differences from an origin of the axis's
/// scale space (design §3.6). They rise or fall strictly, evenly or not.
/// </summary>
internal sealed class SurfaceAxis
{
    private readonly double[] _positions;

    /// <summary>Initializes a new instance of the <see cref="SurfaceAxis"/> class.</summary>
    /// <param name="column">The positions in data units, one for each vertex.</param>
    /// <param name="origin">The origin of the scale space the differences are taken from; 0 with a transform.</param>
    /// <param name="transform">The scale's transform, or null for a scale that is linear in the data's units.</param>
    /// <exception cref="ArgumentException">A position is not finite, or two neighbors do not go the way of the first two.</exception>
    public SurfaceAxis(Column column, long origin, IScale? transform)
    {
        Origin = origin;
        IsEven = column is UniformColumn && transform is null;
        _positions = new double[checked((int)column.Length)];
        for (var i = 0; i < _positions.Length; i++)
        {
            _positions[i] = column.DifferenceAt(i, origin);
        }

        transform?.Forward(_positions, _positions);
        var falls = _positions.Length > 1 && _positions[1] < _positions[0];
        Rising = falls ? Array.ConvertAll(_positions, static p => -p) : _positions;
        for (var i = 0; i < Rising.Length; i++)
        {
            if (!double.IsFinite(Rising[i]) || (i > 0 && !(Rising[i] > Rising[i - 1])))
            {
                throw new ArgumentException(
                    $"The positions of a surface's vertices are finite and rise or fall strictly; vertex {i} is not so.",
                    nameof(column)
                );
            }
        }
    }

    /// <summary>Gets the origin of the scale space the positions are taken from.</summary>
    public long Origin { get; }

    /// <summary>Gets a value indicating whether the vertices are one step apart, so that a cell's diagonal runs through the vertices.</summary>
    public bool IsEven { get; }

    /// <summary>Gets the number of vertices.</summary>
    public int Count => _positions.Length;

    /// <summary>
    /// Gets the positions, with their signs turned when they fall: the deviations of a surface and of its mirror image are
    /// the same, so that the levels are measured on rising positions only.
    /// </summary>
    public double[] Rising { get; }

    /// <summary>Gets a vertex's position, as a difference from <see cref="Origin"/>.</summary>
    /// <param name="index">The vertex.</param>
    public double this[int index] => _positions[index];
}
