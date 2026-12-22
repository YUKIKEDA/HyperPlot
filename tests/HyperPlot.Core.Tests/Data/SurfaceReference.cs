namespace HyperPlot.Tests;

/// <summary>
/// A surface worked out point by point, for the tests of row K4: the original grid's height anywhere, by a search of the
/// cell and barycentric coordinates, and the greatest distance of drawn triangles from it, by trying every place where the
/// difference of two such surfaces can be greatest (a vertex of either, or a crossing of two of their edges).
/// </summary>
internal sealed class SurfaceReference(double[] x, double[] y, double[,] z)
{
    /// <summary>Gets the columns' positions, rising or falling.</summary>
    public double[] X { get; } = x;

    /// <summary>Gets the rows' positions, rising or falling.</summary>
    public double[] Y { get; } = y;

    /// <summary>Gets the heights in the scale space, by column and row.</summary>
    public double[,] Z { get; } = z;

    /// <summary>Returns the triangles a tile draws in a shape, as corners of the grid; those without area are left out.</summary>
    public static List<(int Column, int Row)[]> Triangles(SurfaceLayout layout, int level, int tileColumn, int tileRow, SurfaceEdges edges)
    {
        var (first, count) = SurfaceStitch.ListOf(edges);
        var triangles = new List<(int, int)[]>();
        foreach (var three in SurfaceStitch.Indices.Slice(first, count).ToArray().Chunk(3))
        {
            var corners = Array.ConvertAll(three, index =>
            {
                var step = 1 << level;
                var column = ((tileColumn * 64) + (index % 65)) * step;
                var row = ((tileRow * 64) + (index / 65)) * step;
                return (Column: Math.Min(column, layout.Columns - 1), Row: Math.Min(row, layout.Rows - 1));
            });
            var (a, b, c) = (corners[0], corners[1], corners[2]);
            if (((b.Column - a.Column) * (long)(c.Row - a.Row)) != ((c.Column - a.Column) * (long)(b.Row - a.Row)))
            {
                triangles.Add(corners);
            }
        }

        return triangles;
    }

    /// <summary>Returns the original surface's height at a point, or NaN in a cell with a corner that is not finite.</summary>
    public double At(double px, double py)
    {
        var (i, j) = (CellOf(X, px), CellOf(Y, py));
        var (a, b, c, d) = (Z[i, j], Z[i + 1, j], Z[i, j + 1], Z[i + 1, j + 1]);
        if (!double.IsFinite(a) || !double.IsFinite(b) || !double.IsFinite(c) || !double.IsFinite(d))
        {
            return double.NaN;
        }

        (double, double, double)[] lower = [(X[i], Y[j], a), (X[i + 1], Y[j], b), (X[i], Y[j + 1], c)];
        (double, double, double)[] upper = [(X[i + 1], Y[j + 1], d), (X[i], Y[j + 1], c), (X[i + 1], Y[j], b)];
        var shares = Shares(lower, px, py);
        return shares.A >= 0 ? Height(lower, shares) : Height(upper, Shares(upper, px, py));
    }

    /// <summary>Returns the height of a drawn triangle's plane at a point.</summary>
    public double On((int Column, int Row)[] triangle, double px, double py)
    {
        var corners = Array.ConvertAll(triangle, v => (X[v.Column], Y[v.Row], Z[v.Column, v.Row]));
        return Height(corners, Shares(corners, px, py));
    }

    /// <summary>Returns the greatest |z| difference between a drawn triangle and the original surface.</summary>
    public double Deviation((int Column, int Row)[] triangle)
    {
        var (left, right) = (triangle.Min(v => v.Column), triangle.Max(v => v.Column));
        var (first, last) = (triangle.Min(v => v.Row), triangle.Max(v => v.Row));
        var corners = Array.ConvertAll(triangle, v => (X[v.Column], Y[v.Row], Z[v.Column, v.Row]));
        var most = 0.0;
        void Try(double px, double py) => most = Math.Max(most, Math.Abs(At(px, py) - On(triangle, px, py)));
        for (var j = first; j <= last; j++)
        {
            for (var i = left; i <= right; i++)
            {
                var shares = Shares(corners, X[i], Y[j]);
                if (shares.A >= -1e-9 && shares.B >= -1e-9 && shares.C >= -1e-9)
                {
                    Try(X[i], Y[j]);
                }
            }
        }

        for (var side = 0; side < 3; side++)
        {
            var (from, to) = (triangle[side], triangle[(side + 1) % 3]);
            if (from.Column == to.Column || from.Row == to.Row)
            {
                continue;
            }

            for (var j = first; j <= last; j++)
            {
                for (var i = left; i <= right; i++)
                {
                    if (i < right)
                    {
                        Cross((X[i], Y[j]), (X[i + 1], Y[j]));
                    }

                    if (j < last)
                    {
                        Cross((X[i], Y[j]), (X[i], Y[j + 1]));
                    }

                    if (i < right && j < last)
                    {
                        Cross((X[i + 1], Y[j]), (X[i], Y[j + 1]));
                    }
                }
            }

            void Cross((double X, double Y) p, (double X, double Y) q)
            {
                var (ax, ay) = (X[from.Column], Y[from.Row]);
                var (bx, by) = (X[to.Column] - ax, Y[to.Row] - ay);
                var (dx, dy) = (q.X - p.X, q.Y - p.Y);
                var parallel = (bx * dy) - (by * dx);
                if (Math.Abs(parallel) < 1e-12 * (Math.Abs(bx * dy) + Math.Abs(by * dx)))
                {
                    return;
                }

                var s = (((p.X - ax) * dy) - ((p.Y - ay) * dx)) / parallel;
                var t = (((p.X - ax) * by) - ((p.Y - ay) * bx)) / parallel;
                if (s is >= 0 and <= 1 && t is >= 0 and <= 1)
                {
                    Try(ax + (s * bx), ay + (s * by));
                }
            }
        }

        return most;
    }

    private static int CellOf(double[] positions, double p)
    {
        for (var i = 0; i < positions.Length - 2; i++)
        {
            if ((p - positions[i]) * (p - positions[i + 1]) <= 0)
            {
                return i;
            }
        }

        return positions.Length - 2;
    }

    private static (double A, double B, double C) Shares((double X, double Y, double Z)[] t, double px, double py)
    {
        double Twice((double X, double Y, double Z) p, (double X, double Y, double Z) q) => ((p.X - px) * (q.Y - py)) - ((q.X - px) * (p.Y - py));
        var (a, b, c) = (Twice(t[1], t[2]), Twice(t[2], t[0]), Twice(t[0], t[1]));
        var whole = a + b + c;
        return (a / whole, b / whole, c / whole);
    }

    private static double Height((double X, double Y, double Z)[] t, (double A, double B, double C) shares) =>
        (t[0].Z * shares.A) + (t[1].Z * shares.B) + (t[2].Z * shares.C);
}
