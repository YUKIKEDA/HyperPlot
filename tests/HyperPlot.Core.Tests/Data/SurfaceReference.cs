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

    /// <summary>
    /// Returns the original surface's height at a point, or NaN where no cell that holds the point is drawn: a cell with a
    /// corner that is not finite is a hole, and a drawn cell beside it still has the points of their common edge.
    /// </summary>
    public double At(double px, double py) => At(px, py, (0, X.Length - 1), (0, Y.Length - 1));

    /// <summary>Returns whether all heights of a rectangle of the grid are finite, its edges included.</summary>
    public bool IsWhole((int First, int Last) columns, (int First, int Last) rows)
    {
        for (var j = rows.First; j <= rows.Last; j++)
        {
            for (var i = columns.First; i <= columns.Last; i++)
            {
                if (!double.IsFinite(Z[i, j]))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>Returns whether the four corners of a rectangle of the grid are finite, so that a cell there is drawn.</summary>
    public bool HasCorners((int First, int Last) columns, (int First, int Last) rows) =>
        double.IsFinite(Z[columns.First, rows.First])
        && double.IsFinite(Z[columns.Last, rows.First])
        && double.IsFinite(Z[columns.First, rows.Last])
        && double.IsFinite(Z[columns.Last, rows.Last]);

    /// <summary>
    /// Returns the sizes in x, y, and z of a rectangle of the grid, z over its finite heights, and whether the grid draws a
    /// cell of it.
    /// </summary>
    public (double X, double Y, double Z, bool Draws) SizeOf((int First, int Last) columns, (int First, int Last) rows)
    {
        var (lower, upper, draws) = (double.PositiveInfinity, double.NegativeInfinity, false);
        for (var j = rows.First; j <= rows.Last; j++)
        {
            for (var i = columns.First; i <= columns.Last; i++)
            {
                if (double.IsFinite(Z[i, j]))
                {
                    (lower, upper) = (Math.Min(lower, Z[i, j]), Math.Max(upper, Z[i, j]));
                }

                draws |= i < columns.Last && j < rows.Last && HasCorners((i, i + 1), (j, j + 1));
            }
        }

        return (Math.Abs(X[columns.Last] - X[columns.First]), Math.Abs(Y[rows.Last] - Y[rows.First]), upper - lower, draws);
    }

    /// <summary>Returns the height at a point from the cells of a rectangle of the grid that hold it, or NaN.</summary>
    private double At(double px, double py, (int First, int Last) columns, (int First, int Last) rows)
    {
        // A crossing worked out on a grid line can round to the cell past the rectangle.
        var (column, row) = (Math.Clamp(CellOf(X, px), columns.First, columns.Last - 1), Math.Clamp(CellOf(Y, py), rows.First, rows.Last - 1));
        for (var j = row; j <= row + 1 && j < rows.Last; j++)
        {
            for (var i = column; i <= column + 1 && i < columns.Last; i++)
            {
                if ((i == column || X[i] == px) && (j == row || Y[j] == py) && InCell(i, j, px, py) is var height && double.IsFinite(height))
                {
                    return height;
                }
            }
        }

        return double.NaN;
    }

    private double InCell(int i, int j, double px, double py)
    {
        var (a, b, c, d) = (Z[i, j], Z[i + 1, j], Z[i, j + 1], Z[i + 1, j + 1]);
        if (!double.IsFinite(a) || !double.IsFinite(b) || !double.IsFinite(c) || !double.IsFinite(d))
        {
            return double.NaN;
        }

        ReadOnlySpan<(double, double, double)> lower = [(X[i], Y[j], a), (X[i + 1], Y[j], b), (X[i], Y[j + 1], c)];
        ReadOnlySpan<(double, double, double)> upper = [(X[i + 1], Y[j + 1], d), (X[i], Y[j + 1], c), (X[i + 1], Y[j], b)];
        var shares = Shares(lower, px, py);
        return shares.A >= 0 ? Height(lower, shares) : Height(upper, Shares(upper, px, py));
    }

    /// <summary>Returns the height of a drawn triangle's plane at a point.</summary>
    public double On((int Column, int Row)[] triangle, double px, double py)
    {
        var corners = Array.ConvertAll(triangle, v => (X[v.Column], Y[v.Row], Z[v.Column, v.Row]));
        return Height(corners, Shares(corners, px, py));
    }

    /// <summary>Returns the greatest |z| difference between a drawn triangle and the original surface, both without a hole.</summary>
    public double Deviation((int Column, int Row)[] triangle) => DeviationOf(triangle, gaps: false);

    /// <summary>Returns the greatest |z| difference between a drawn triangle and the original surface.</summary>
    /// <param name="triangle">The triangle's corners.</param>
    /// <param name="gaps">
    /// Whether the places where one of the two is not drawn are passed over; otherwise the answer is NaN when there is one.
    /// </param>
    public double Deviation((int Column, int Row)[] triangle, bool gaps) => DeviationOf(triangle, gaps);

    private double DeviationOf((int Column, int Row)[] triangle, bool gaps)
    {
        var (left, right) = (triangle.Min(v => v.Column), triangle.Max(v => v.Column));
        var (first, last) = (triangle.Min(v => v.Row), triangle.Max(v => v.Row));
        var corners = Array.ConvertAll(triangle, v => (X[v.Column], Y[v.Row], Z[v.Column, v.Row]));
        var most = 0.0;
        void Try(double px, double py)
        {
            var difference = Math.Abs(At(px, py, (left, right), (first, last)) - Height(corners, Shares(corners, px, py)));
            most = gaps && double.IsNaN(difference) ? most : Math.Max(most, difference);
        }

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
        // The first cell whose end is not before p, in the direction the positions go.
        var rises = positions[^1] > positions[0];
        var (low, high) = (0, positions.Length - 2);
        while (low < high)
        {
            var middle = (low + high) / 2;
            (low, high) = (rises ? positions[middle + 1] >= p : positions[middle + 1] <= p) ? (low, middle) : (middle + 1, high);
        }

        return low;
    }

    private static (double A, double B, double C) Shares(ReadOnlySpan<(double X, double Y, double Z)> t, double px, double py)
    {
        double Twice((double X, double Y, double Z) p, (double X, double Y, double Z) q) => ((p.X - px) * (q.Y - py)) - ((q.X - px) * (p.Y - py));
        var (a, b, c) = (Twice(t[1], t[2]), Twice(t[2], t[0]), Twice(t[0], t[1]));
        var whole = a + b + c;
        return (a / whole, b / whole, c / whole);
    }

    private static double Height(ReadOnlySpan<(double X, double Y, double Z)> t, (double A, double B, double C) shares) =>
        (t[0].Z * shares.A) + (t[1].Z * shares.B) + (t[2].Z * shares.C);
}
