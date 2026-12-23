using System.Numerics;

namespace HyperPlot;

/// <summary>A text drawn beside an axis box (design §13.2 "軸の箱", row K1): a tick's label, or an axis's title.</summary>
/// <param name="Axis">The axis it belongs to: 0 is x, 1 is y, and 2 is z.</param>
/// <param name="IsTitle">Whether it is the axis's title, not a tick's label.</param>
/// <param name="Low">The upper left corner of its rectangle, in physical pixels.</param>
/// <param name="High">The lower right corner of its rectangle.</param>
internal readonly record struct BoxText3D(int Axis, bool IsTitle, Vector2 Low, Vector2 High)
{
    /// <summary>Returns whether a pixel lies in the text's rectangle.</summary>
    /// <param name="pixel">The pixel.</param>
    /// <returns>Whether it does.</returns>
    public bool Contains(Vector2 pixel) => pixel.X >= Low.X && pixel.X < High.X && pixel.Y >= Low.Y && pixel.Y < High.Y;
}
