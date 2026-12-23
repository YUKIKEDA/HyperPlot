namespace HyperPlot;

/// <summary>
/// How a layer of more than 131,072 elements draws them (design §5.5.3 "行 R3e3 の大きなデータの道", row R3e3): each one, or a
/// density that shows how much of each pixel they cover. A layer of at most 131,072 elements draws each one whatever it
/// holds.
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
    /// Each element, as long as the view holds at most 131,072 of them by an exact count, and a density above that. The
    /// count is made off the frame: until it is there, the frame shows what it drew before.
    /// </summary>
    Elements = 1,

    /// <summary>Always a density.</summary>
    Density = 2,
}
