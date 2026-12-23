using System.Numerics;
using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>
/// A picture that the workers made of one view (design §5.5.3 "1 つの画面の密度"): a color a physical pixel, and what a hit test
/// reads of the pixel. It says nothing of what was drawn in it.
/// </summary>
/// <remarks>
/// The workers write it before the frame takes it, and nothing writes it after. The arrays may be longer than the picture:
/// they pass from a picture given up to the next one.
/// </remarks>
internal sealed class ViewPicture
{
    /// <summary>The series of a pixel that nothing is drawn in.</summary>
    public const ushort NoSeries = ushort.MaxValue;

    private const int Side = RasterPyramid.TileSide;

    private readonly int[] _slots;
    private readonly bool[] _drawn;

    /// <summary>Initializes a new instance of the <see cref="ViewPicture"/> class.</summary>
    /// <param name="view">The view.</param>
    /// <param name="hasValues">Whether a pixel has a value beside its color.</param>
    /// <param name="old">A picture given up, whose arrays this one takes when they are long enough, or <see langword="null"/>.</param>
    public ViewPicture(in PictureView view, bool hasValues, ViewPicture? old)
    {
        View = view;
        (Width, Height) = (view.Width, view.Height);
        (Columns, Rows) = (RasterPyramid.TilesOf(Width), RasterPyramid.TilesOf(Height));
        var length = checked(Width * Height);
        Pixels = old is not null && old.Pixels.Length >= length ? old.Pixels : new uint[length];
        Series = old is not null && old.Series.Length >= length ? old.Series : new ushort[length];
        Values =
            !hasValues ? []
            : old is not null && old.Values.Length >= length ? old.Values
            : new float[length];
        _slots = new int[Columns * Rows];
        _drawn = new bool[Columns * Rows];
    }

    /// <summary>Gets the view.</summary>
    public PictureView View { get; }

    /// <summary>Gets the pixels of a row.</summary>
    public int Width { get; }

    /// <summary>Gets the number of rows.</summary>
    public int Height { get; }

    /// <summary>Gets the tiles of a row.</summary>
    public int Columns { get; }

    /// <summary>Gets the number of rows of tiles.</summary>
    public int Rows { get; }

    /// <summary>Gets the colors, premultiplied, R in the low byte, the top row first.</summary>
    public uint[] Pixels { get; }

    /// <summary>Gets the series drawn last in each pixel, or <see cref="NoSeries"/>.</summary>
    public ushort[] Series { get; }

    /// <summary>Gets the value of each pixel, or nothing for a picture without values.</summary>
    public float[] Values { get; }

    /// <summary>Marks the tile of a pixel as one that something is drawn in. A tile not marked is never sent. Any thread.</summary>
    public void Mark(int x, int y) => Volatile.Write(ref _drawn[((y / Side) * Columns) + (x / Side)], true);

    /// <summary>
    /// Asks the cache for every tile that something is drawn in, which sends the missing ones within the frame's budget.
    /// </summary>
    /// <param name="cache">The cache.</param>
    /// <returns>Whether every one is there.</returns>
    public bool Request(ResidencyCache cache)
    {
        var all = true;
        for (var tile = 0; tile < _slots.Length; tile++)
        {
            _slots[tile] = _drawn[tile] ? cache.RequestPicture(this, tile % Columns, tile / Columns) : -1;
            all &= !_drawn[tile] || _slots[tile] >= 0;
        }

        return all;
    }

    /// <summary>
    /// Records the tiles that the last <see cref="Request"/> found, where the picture's view lies in the frame's.
    /// </summary>
    /// <param name="list">The list, clipped to what the picture may cover.</param>
    /// <param name="left">The panel's left edge.</param>
    /// <param name="top">The panel's top edge.</param>
    /// <param name="now">The frame's view.</param>
    /// <returns><see langword="false"/> when the picture cannot be moved there, and nothing is recorded.</returns>
    public bool Draw(RenderList list, int left, int top, in PictureView now)
    {
        if (!TryPlace(now, out var x, out var y))
        {
            return false;
        }

        for (var tile = 0; tile < _slots.Length; tile++)
        {
            var slot = _slots[tile];
            if (slot < 0)
            {
                continue;
            }

            var (u, v) = ((tile % Columns) * Side, (tile / Columns) * Side);
            list.DrawImage(
                new ImageInstance
                {
                    Origin = new Vector2((float)(left + x.Offset + (x.Scale * u)), (float)(top + y.Offset + (y.Scale * v))),
                    AlongU = new Vector2((float)x.Scale, 0),
                    AlongV = new Vector2(0, (float)y.Scale),
                    Range = new Vector4(0, 0, Math.Min(Side, Width - u), Math.Min(Side, Height - v)),
                    SampleScale = 1,
                    Slice = (uint)(slot % ResidencyCache.PageSlots),
                    Flags = ImageInstance.Rgba,
                    Opacity = 1,
                },
                ImagePlan.PageOf(rgba: true, slot)
            );
        }

        return true;
    }

    /// <summary>Returns where the picture lies on the screen's two axes in a frame's view: pixel p at Offset + Scale · p from the panel's edge.</summary>
    public bool TryPlace(in PictureView now, out (double Scale, double Offset) x, out (double Scale, double Offset) y)
    {
        (x, y) = (default, default);
        if (
            now.Flipped != View.Flipped
            || !View.Along.TryMoveTo(now.Along, out var alongScale, out var alongOffset)
            || !View.Across.TryMoveTo(now.Across, out var acrossScale, out var acrossOffset)
        )
        {
            return false;
        }

        (x, y) = View.Flipped ? ((acrossScale, acrossOffset), (alongScale, alongOffset)) : ((alongScale, alongOffset), (acrossScale, acrossOffset));
        return true;
    }

    /// <summary>
    /// Copies a tile into a face of the cache, a border of a pixel around it: the picture's own pixels beside the tile, and
    /// nothing past the picture's edge.
    /// </summary>
    /// <param name="column">The tile's column.</param>
    /// <param name="row">The tile's row.</param>
    /// <param name="face">The face, <see cref="ResidencyCache.Side"/> pixels a row.</param>
    public void CopyTile(int column, int row, Span<uint> face)
    {
        var (left, top) = ((column * Side) - 1, (row * Side) - 1);
        var (from, to) = (Math.Max(left, 0), Math.Min(left + ResidencyCache.Side, Width));
        for (var y = 0; y < ResidencyCache.Side; y++)
        {
            var line = face.Slice(y * ResidencyCache.Side, ResidencyCache.Side);
            line.Clear();
            var at = top + y;
            if (at >= 0 && at < Height)
            {
                Pixels.AsSpan((at * Width) + from, to - from).CopyTo(line[(from - left)..]);
            }
        }
    }
}
