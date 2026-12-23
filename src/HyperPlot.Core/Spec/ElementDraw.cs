namespace HyperPlot;

/// <summary>
/// How a layer of rects, segments, or number-colored bars, rules, or error bars draws its elements (design §5.5.3, rows R3e3
/// and R3e5): each one, or a density that shows how much of each pixel they cover. Whatever a layer holds, one whose elements
/// would take longer than a frame has is a density: the time of the pixels they paint and of recording them, summed with the
/// frame's other layers, longest first, and scaled by <see cref="Rendering.FrameTick.GpuTimeScale"/>. It goes back under 0.8 times that
/// time. A layer of at most 131,072 elements draws each one while there is time, whatever it holds. A polar panel has no
/// density: number-colored rules, segments, and error bars that take too long there are drawn at equal steps of their rows.
/// </summary>
public enum ElementDraw
{
    /// <summary>
    /// Switches by the elements in view: to a density above 131,072 of them, and back at 0.8 times that. The count is an upper
    /// bound that a frame finds without reading an element, so a view cut from a very large layer along one axis alone may
    /// stay a density with fewer.
    /// </summary>
    Auto = 0,

    /// <summary>
    /// Each element, as long as the view holds at most 131,072 of them by an exact count and there is time to draw them, and
    /// a density otherwise. The count is made off the frame: until it is there, the frame shows what it drew before.
    /// </summary>
    Elements = 1,

    /// <summary>Always a density.</summary>
    Density = 2,
}
