namespace HyperPlot;

/// <summary>A cube of an octree in the coordinates where that of level 0 is [0, 1]³: its low corner and its side.</summary>
/// <param name="X">The corner's x.</param>
/// <param name="Y">The corner's y.</param>
/// <param name="Z">The corner's z.</param>
/// <param name="Side">The side.</param>
internal readonly record struct OctreeCube(double X, double Y, double Z, double Side)
{
    /// <summary>Returns the cube of a node.</summary>
    /// <param name="node">The node.</param>
    /// <returns>The cube, exactly.</returns>
    public static OctreeCube Of(in OctreeNode node)
    {
        var side = 1.0 / (1 << node.Level);
        return new OctreeCube(
            SpatialCode.Axis3(node.Code, 0) * side,
            SpatialCode.Axis3(node.Code, 1) * side,
            SpatialCode.Axis3(node.Code, 2) * side,
            side
        );
    }

    /// <summary>Returns one of the eight cubes of half the side.</summary>
    /// <param name="number">The number: bit 0 is the upper half of x, bit 1 that of y, and bit 2 that of z.</param>
    /// <returns>The cube, exactly.</returns>
    public OctreeCube Child(int number)
    {
        var half = Side / 2;
        return new OctreeCube(X + ((number & 1) * half), Y + (((number >> 1) & 1) * half), Z + ((number >> 2) * half), half);
    }
}
