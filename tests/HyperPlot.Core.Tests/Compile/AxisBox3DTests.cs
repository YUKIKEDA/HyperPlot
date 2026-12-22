namespace HyperPlot.Tests;

/// <summary>
/// The faces and the edges of the axis box (design §13.2 "軸の箱", §10 row K1), against matplotlib v3.10.0's choice, ported
/// line by line from <c>lib/mpl_toolkits/mplot3d/axis3d.py</c> with the depths of <see cref="CameraReference"/>.
/// </summary>
public sealed class AxisBox3DTests
{
    // The corners in the order of _transformed_cube, and _PLANES, the two faces of each axis.
    private static readonly int[][] Cube =
    [
        [0, 0, 0],
        [1, 0, 0],
        [1, 1, 0],
        [0, 1, 0],
        [0, 0, 1],
        [1, 0, 1],
        [1, 1, 1],
        [0, 1, 1],
    ];

    private static readonly int[][] Planes =
    [
        [0, 3, 7, 4],
        [1, 2, 6, 5],
        [0, 1, 5, 4],
        [3, 2, 6, 7],
        [0, 1, 2, 3],
        [4, 5, 6, 7],
    ];

    // "juggled" and "tickdir" of _AXINFO.
    private static readonly int[][] Juggled =
    [
        [1, 0, 2],
        [0, 1, 2],
        [0, 2, 1],
    ];

    private static readonly int[] TickDirections = [1, 0, 0];

    /// <summary>
    /// The far faces, the axes' edges, and the ticks' directions are matplotlib's, from every octant, straight at a face, and
    /// from the poles, for every projection and ratio of the box.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Azimuths every 15° over two turns and 0.05° beside each quarter turn; elevations every 15° from −90° to 90° and
    ///   ±0.05°; orthographic and fields of view of 0.8 and 3; the cube and a box of 1:2:0.25.
    ///
    /// Steps:
    /// - Choose the faces and the edges of each camera.
    /// - Compute matplotlib's: _get_coord_info on the mean projected depths, with its rule for the views straight at a face,
    ///   _get_axis_line_edge_points, _get_tickdir, and the sign of _draw_ticks. An axis whose faces are equally far without
    ///   that rule takes "not farther", the comparison's result without its rounding.
    ///
    /// Expected:
    /// - Far, Near, and each edge's ends, tick axis, and tick sign are equal, and all 8 octants occurred.
    /// </remarks>
    [Fact]
    public void Of_EveryDirection_ChoosesAsMatplotlib()
    {
        var far = new HashSet<Double3>();
        var quarters = Enumerable.Range(-4, 9).SelectMany(q => (double[])[(q * 90) - 0.05, (q * 90) + 0.05]);
        var azimuths = Enumerable.Range(-24, 49).Select(i => i * 15.0).Concat(quarters).ToArray();
        var elevations = Enumerable.Range(-6, 13).Select(i => i * 15.0).Concat([-0.05, 0.05]).ToArray();
        decimal[][] boxes =
        [
            [1, 1, 1],
            [1, 2, 0.25m],
        ];
        foreach (var half in boxes)
        {
            // The reference's sphere is that of the cube: bring the longer box inside it.
            var scale = half[1] > 1 ? 0.7m : 1;
            foreach (var projection in (Projection3D[])[default, Projection3D.Perspective(0.8), Projection3D.Perspective(3)])
            {
                foreach (var azimuth in azimuths)
                {
                    foreach (var elevation in elevations)
                    {
                        var camera = new Camera3D(azimuth * Math.PI / 180, elevation * Math.PI / 180, projection);
                        var highs = Highs(camera, [.. half.Select(h => h * scale)]);
                        var box = AxisBox3D.Of(camera);
                        far.Add(box.Far);
                        AssertBox(highs, box, $"{azimuth}°, {elevation}°, {projection}");
                    }
                }
            }
        }

        Assert.Equal(8, far.Count);
    }

    /// <summary>
    /// A view straight at a face keeps its edges after whole turns, whose angle misses the view's by rounding.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - The front, back, and side views at the elevation 0, and the top view at the azimuth −π/2.
    ///
    /// Steps:
    /// - Choose the edges at the view and after 1 to 1,000 turns either way.
    ///
    /// Expected:
    /// - The choice is the same each time. In the front and the top view the edges are those at the left and below: z at low
    ///   x, and x at low z or low y.
    /// </remarks>
    [Fact]
    public void Of_WholeTurns_KeepsTheEdges()
    {
        foreach (
            var (azimuth, elevation) in ((double, double)[])[(-Math.PI / 2, 0), (Math.PI / 2, 0), (0, 0), (Math.PI, 0), (-Math.PI / 2, Math.PI / 2)]
        )
        {
            var box = AxisBox3D.Of(new Camera3D(azimuth, elevation, default));
            for (var turns = -1000; turns <= 1000; turns++)
            {
                Assert.Equal(box, AxisBox3D.Of(new Camera3D(azimuth + (turns * Math.Tau), elevation, default)));
            }
        }

        var front = AxisBox3D.Of(CameraMotion3D.Preset(PresetView3D.Front, default));
        Assert.Equal((-1.0, -1.0), (front.Edge(2).Start.X, front.Edge(0).Start.Z));
        var top = AxisBox3D.Of(CameraMotion3D.Preset(PresetView3D.Top, default));
        Assert.Equal((-1.0, -1.0), (top.Edge(1).Start.X, top.Edge(0).Start.Y));
    }

    private static void AssertBox(bool[] highs, AxisBox3D box, string where)
    {
        // minmax = where(highs, maxs, mins) and maxmin = where(~highs, maxs, mins).
        int[] minmax = [.. highs.Select(high => high ? 1 : -1)];
        int[] maxmin = [.. highs.Select(high => high ? -1 : 1)];
        AssertCorner(minmax, box.Far, $"{where}: the far corner");
        AssertCorner(maxmin, box.Near, $"{where}: the near corner");
        for (var axis = 0; axis < 3; axis++)
        {
            // position is 'default' and _vertical_axis is 2.
            int[] edge0 = [.. minmax];
            edge0[Juggled[axis][0]] = maxmin[Juggled[axis][0]];
            int[] edge1 = [.. edge0];
            edge1[Juggled[axis][1]] = maxmin[Juggled[axis][1]];

            // _draw_ticks: the longer part (inward_factor, 0.2) goes against tickdelta, the shorter (0.1) along it.
            var direction = TickDirections[axis];
            var longer = highs[direction] ? -1 : 1;
            var edge = box.Edge(axis);
            AssertCorner(edge0, edge.Start, $"{where}: the start of axis {axis}");
            AssertCorner(edge1, edge.End, $"{where}: the end of axis {axis}");
            Assert.True((direction, longer) == (edge.TickAxis, edge.TickSign), $"{where}: the ticks of axis {axis}");
        }
    }

    private static void AssertCorner(int[] expected, Double3 actual, string what) =>
        Assert.True(new Double3(expected[0], expected[1], expected[2]) == actual, $"{what}: expected {string.Join(", ", expected)}, got {actual}");

    private static bool[] Highs(Camera3D camera, decimal[] half)
    {
        var depths = Cube.Select(corner => CameraReference.Project(camera, 100, 100, [.. corner.Select((c, i) => c == 0 ? -half[i] : half[i])]).Depth)
            .ToArray();
        var means = Planes.Select(plane => plane.Average(corner => depths[corner])).ToArray();
        var equals = new bool[3];
        var highs = new bool[3];
        for (var i = 0; i < 3; i++)
        {
            // The angles are doubles, so a quarter turn is off by up to 1e-15: the bound is above that and below the 0.05°
            // beside it.
            equals[i] = Math.Abs(means[2 * i] - means[(2 * i) + 1]) <= 1e-13m;
            highs[i] = !equals[i] && means[2 * i] < means[(2 * i) + 1];
        }

        if (equals.Count(equal => equal) == 2)
        {
            highs = Array.IndexOf(equals, false) switch
            {
                2 => [true, true, highs[2]],
                1 => [true, highs[1], false],
                _ => [highs[0], false, false],
            };
        }

        return highs;
    }
}
