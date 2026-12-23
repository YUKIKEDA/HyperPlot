namespace HyperPlot;

/// <summary>
/// The scale space a surface's levels are measured in (design §13.5, row K4): the positions of its columns and rows, and
/// how z is mapped. Another scale is another object, which the levels follow by reference.
/// </summary>
/// <param name="x">The columns' positions.</param>
/// <param name="y">The rows' positions.</param>
/// <param name="zOrigin">The origin of z's scale space; 0 with a transform.</param>
/// <param name="zTransform">
/// The z scale's transform, or null for a scale that is linear in the data's units. The workers call its
/// <see cref="IScale.Forward"/> from several threads at once.
/// </param>
internal sealed class SurfaceSpace(SurfaceAxis x, SurfaceAxis y, long zOrigin, IScale? zTransform)
{
    /// <summary>Gets the columns' positions.</summary>
    public SurfaceAxis X { get; } = x;

    /// <summary>Gets the rows' positions.</summary>
    public SurfaceAxis Y { get; } = y;

    /// <summary>Gets the origin of z's scale space.</summary>
    public long ZOrigin { get; } = zOrigin;

    /// <summary>Gets the z scale's transform, or null for a scale that is linear in the data's units.</summary>
    public IScale? ZTransform { get; } = zTransform;

    /// <summary>Returns whether another space maps z as this one does, so that the heights of the tiles are the same.</summary>
    public bool HasSameZ(SurfaceSpace? other) => other is not null && ZOrigin == other.ZOrigin && ReferenceEquals(ZTransform, other.ZTransform);
}
