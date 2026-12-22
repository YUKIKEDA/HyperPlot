namespace HyperPlot;

/// <summary>
/// The edge of the axis box that carries an axis's line, ticks, and labels (design §13.2 "軸の箱"). A corner's components are
/// −1 or 1, the low or the high side of the box on each axis; the box's half size scales them.
/// </summary>
/// <param name="Start">The edge's end on the axis's far side.</param>
/// <param name="End">The edge's end on the axis's near side.</param>
/// <param name="TickAxis">The axis the ticks run along: 0 is x, 1 is y, and 2 is z.</param>
/// <param name="TickSign">The direction along <paramref name="TickAxis"/> that leaves the box, −1 or 1: the ticks' longer part and the labels go that way.</param>
internal readonly record struct BoxEdge3D(Double3 Start, Double3 End, int TickAxis, int TickSign);
