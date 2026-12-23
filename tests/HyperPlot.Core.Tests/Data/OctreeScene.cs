using HyperPlot.Rendering;

namespace HyperPlot.Tests;

/// <summary>
/// A view of octree points for the tests: a camera, the shown ranges, and a panel, and which points show in it by a
/// projection of the data values themselves.
/// </summary>
internal sealed class OctreeScene
{
    private readonly OctreeData _data;

    private OctreeScene(OctreeData data, OctreeView view) => (_data, View) = (data, view);

    /// <summary>Gets the names of the scenes over any points. "from above", with parallel rays along z, is for points on a line.</summary>
    public static TheoryData<string> Names => ["perspective", "orthographic", "zoomed", "reversed", "wide angle", "small panel"];

    /// <summary>Gets the view.</summary>
    public OctreeView View { get; }

    /// <summary>Makes a scene over points with a view of the caller's own.</summary>
    public static OctreeScene Of(OctreeData data, OctreeView view) => new(data, view);

    /// <summary>Makes a scene over points.</summary>
    public static OctreeScene Of(OctreeData data, string name)
    {
        var orthographic = name is "orthographic" or "small panel" or "from above";
        var angle = name == "wide angle" ? 2.6 : Math.PI / 4;
        var camera = new Camera3D(
            0.6,
            name == "from above" ? Math.PI / 2 : 0.5,
            orthographic ? Projection3D.Orthographic : Projection3D.Perspective(angle)
        );

        // The zoomed ranges cut the cubes, and one begins before the data. Their origins are not those of the octree.
        var (x, y, z) =
            name == "zoomed"
                ? (new ScaleRange(-3, 3.3, 3.45), new ScaleRange(2, -1.7, -1.55), new ScaleRange(0, -0.2, 0.7))
                : (new ScaleRange(0, 0, 1), new ScaleRange(0, 0, 1), new ScaleRange(0, 0, 1));
        var descending = name == "reversed";
        var box = name == "reversed" ? BoxExtent3D.FromRatio(3, 2, 1) : BoxExtent3D.Cube;
        var transform = BoxTransform3D.Create(camera, box, new(x, descending), new(y, false), new(z, descending), 40, 30, 500, 400);
        if (name == "small panel")
        {
            // A panel that shows a corner of the box: the same matrix with its pixels moved past the panel's edges.
            transform = Changed(transform, (row, column) => transform[row, column] * (row < 2 ? 5 : 1));
        }

        return new OctreeScene(data, new OctreeView(transform, x, y, z));
    }

    /// <summary>Returns the scene with all pixels moved to the right, and the panel where it is.</summary>
    public OctreeScene Moved(double pixels)
    {
        // Row 3 of the matrix is w, and half the panel's width is one unit of x / w.
        var t = View.Transform;
        var moved = Changed(t, (row, column) => t[row, column] + (row == 0 ? 2 * pixels / t.Width * t[3, column] : 0));
        return new OctreeScene(_data, View with { Transform = moved });
    }

    /// <summary>Returns the pixel of a row, or <see langword="null"/> when the row does not show.</summary>
    public (double X, double Y)? PixelOf(int row)
    {
        if (!_data.IsFinite(row) || !Holds(View.X, _data.X[row]) || !Holds(View.Y, _data.Y[row]) || !Holds(View.Z, _data.Z[row]))
        {
            return null;
        }

        var (x, y) = Project(_data.X[row], _data.Y[row], _data.Z[row]);
        var t = View.Transform;
        return x >= t.Left && x <= t.Left + t.Width && y >= t.Top && y <= t.Top + t.Height ? (x, y) : null;
    }

    /// <summary>Returns the pixel of a place of the data.</summary>
    public (double X, double Y) Project(double x, double y, double z)
    {
        var t = View.Transform;
        var p = t.Project(new Double3(x - t.OriginX - t.OffsetX, y - t.OriginY - t.OffsetY, z - t.OriginZ - t.OffsetZ));
        return (p.X, p.Y);
    }

    /// <summary>Returns whether a range holds a value, its ends included.</summary>
    public static bool Holds(in ScaleRange range, double value) => value >= range.Origin + range.Lower && value <= range.Origin + range.Upper;

    private static Transform3D Changed(Transform3D transform, Func<int, int, double> element)
    {
        var matrix = new double[16];
        for (var i = 0; i < matrix.Length; i++)
        {
            matrix[i] = element(i / 4, i % 4);
        }

        return new Transform3D(
            matrix,
            [transform.OriginX, transform.OriginY, transform.OriginZ],
            [transform.OffsetX, transform.OffsetY, transform.OffsetZ],
            transform.Left,
            transform.Top,
            transform.Width,
            transform.Height
        );
    }
}
