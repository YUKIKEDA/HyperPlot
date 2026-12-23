using HyperPlot.Rendering;

namespace HyperPlot;

/// <summary>
/// The pictures of one drawing in a panel (design §5.5.3 "1 つの画面の密度"): the one made for the frame's view, and while the
/// view moves the last one moved and stretched, over a picture of the whole data. The workers make them, one at a time.
/// </summary>
/// <remarks>
/// The frame's thread only. A frame that starts no picture allocates nothing, and one that does allocates no pixels once four
/// pictures are there. Each takes 9 bytes a pixel, or 13 with values: the panel's pixels bound them, not the data.
/// </remarks>
internal sealed class ViewPictures
{
    // The pictures given up, whose arrays the next ones take: with those drawn, sent, and made they are at most four, as a new
    // array is made only when none is here.
    private readonly Stack<ViewPicture> _spares = new(4);

    private Job? _job;
    private Made? _shown;
    private Made? _next;
    private Made? _whole;

    private ResidencyCache? _cache;

    /// <summary>Gets the picture drawn, or <see langword="null"/> before the first one.</summary>
    public ViewPicture? Shown => _shown?.Picture;

    /// <summary>Gets a value indicating whether the last recording lacked a tile that the frame's budget left out.</summary>
    public bool IsMissing { get; private set; }

    /// <summary>
    /// Takes what the workers have made and sends its tiles. A finished picture is shown once all of its tiles are there.
    /// </summary>
    /// <remarks>
    /// A picture whose tiles are being sent, some frames of them, is shown before the one made after it is taken: a view or a
    /// table that changes with every frame would otherwise replace each before it is shown, and show none.
    /// </remarks>
    /// <param name="cache">The cache.</param>
    /// <param name="waits">Whether the frame shows a finished picture at once, for a render that waits.</param>
    /// <param name="hasStandIn">Whether the caller draws something else until a picture is whole.</param>
    public void Step(ResidencyCache cache, bool waits, bool hasStandIn = false)
    {
        _cache = cache;
        ShowNext();
        if (_job is { Task.IsCompleted: true } job && (_next is null || job.IsAside))
        {
            _job = null;
            job.Task.GetAwaiter().GetResult();
            Take(job);
            ShowNext();
        }

        void ShowNext()
        {
            // With nothing to stand in for it, the first picture is shown tile by tile.
            if (_next is { } next && (next.Picture.Request(cache) || waits || (_shown is null && !hasStandIn)))
            {
                _next = null;
                var old = _shown;
                _shown = next;
                GiveUp(old);
            }
        }
    }

    /// <summary>Returns whether the picture shown is the one of a view and a state of what it shows.</summary>
    public bool Shows(in PictureView view, long state) => _shown is { } shown && shown.Is(view, state);

    /// <summary>Returns whether the picture shown is of a state or a later one and, moved to a view, covers at least half of it.</summary>
    public bool Reaches(in PictureView view, long oldest)
    {
        if (_shown is not { } shown || shown.State < oldest || !shown.Picture.TryPlace(view, out var x, out var y))
        {
            return false;
        }

        var (left, right) = Inner(x.Offset, x.Offset + (x.Scale * shown.Picture.Width), view.Width);
        var (top, bottom) = Inner(y.Offset, y.Offset + (y.Scale * shown.Picture.Height), view.Height);
        return 2L * (right - left) * (bottom - top) >= (long)view.Width * view.Height;
    }

    /// <summary>
    /// Returns whether the picture of a view has to be made: it is not there and not being made. When the picture of the whole
    /// data is the view's own, it is shown next and none is made.
    /// </summary>
    public bool Needs(in PictureView view, long state)
    {
        if (Shows(view, state) || (_next is { } next && next.Is(view, state)))
        {
            return false;
        }

        if (_whole is { } whole && whole.Is(view, state))
        {
            _next ??= whole;
            return false;
        }

        if (_job is { } job)
        {
            // The whole data's picture waits for the view's own. A view's own is always made to its end, one of the whole data
            // too: a view that moves with every frame, as a growing table's does, would have none otherwise.
            if (job.IsAside && !job.Is(view, state))
            {
                job.Painter.Cancel();
            }

            return false;
        }

        return true;
    }

    /// <summary>Returns whether the picture of the whole data is not there, and nothing is being made.</summary>
    public bool NeedsWhole(long state) => _job is null && _next is null && !(_whole is { } whole && whole.State == state);

    /// <summary>Starts a picture. Nothing else is being made.</summary>
    /// <param name="painter">What makes it.</param>
    /// <param name="view">The view.</param>
    /// <param name="state">The number of the state of what it shows.</param>
    /// <param name="isWhole">Whether the view holds the whole data.</param>
    /// <param name="isAside">Whether the picture is only kept for the frames whose view moves.</param>
    public void Start(PicturePainter painter, in PictureView view, long state, bool isWhole, bool isAside)
    {
        _ = _spares.TryPop(out var spare);
        var picture = new ViewPicture(view, painter.HasValues, spare);
        _job = new Job(picture, state, isWhole, isAside, painter, painter.Paint(picture));
    }

    /// <summary>Waits for the picture being made, for a render that waits.</summary>
    public void Wait() => _job?.Task.GetAwaiter().GetResult();

    /// <summary>
    /// Records the picture shown, moved to the frame's view, and beside it the picture of the whole data.
    /// </summary>
    /// <param name="context">The recording, clipped to the panel, which it is again after the call.</param>
    /// <param name="view">The frame's view.</param>
    public void Draw(RecordContext context, in PictureView view)
    {
        IsMissing = false;
        if (_shown is not { } shown)
        {
            return;
        }

        IsMissing = !shown.Picture.Request(context.Images);
        var panel = context.Panel;
        if (shown.Picture.View == view)
        {
            _ = shown.Picture.Draw(context.List, panel.Left, panel.Top, view);
            return;
        }

        if (shown.Picture.TryPlace(view, out var x, out var y))
        {
            // The picture covers whole pixels alone, and the other one the rest.
            var (left, right) = Inner(x.Offset, x.Offset + (x.Scale * shown.Picture.Width), panel.Width);
            var (top, bottom) = Inner(y.Offset, y.Offset + (y.Scale * shown.Picture.Height), panel.Height);
            DrawAround(context, view, left, top, right, bottom);
            context.List.SetClip(panel.Left + left, panel.Top + top, right - left, bottom - top);
            _ = shown.Picture.Draw(context.List, panel.Left, panel.Top, view);
            context.ClipToPanel();
        }
        else
        {
            DrawAround(context, view, 0, 0, 0, 0);
        }
    }

    /// <summary>Records the picture of the whole data in the panel but for a rectangle of it, which something else covers.</summary>
    /// <param name="context">The recording, clipped to the panel, which it is again after the call.</param>
    /// <param name="view">The frame's view.</param>
    /// <param name="left">The rectangle's left edge from the panel's.</param>
    /// <param name="top">The rectangle's top edge.</param>
    /// <param name="right">The rectangle's right edge.</param>
    /// <param name="bottom">The rectangle's bottom edge.</param>
    public void DrawAround(RecordContext context, in PictureView view, int left, int top, int right, int bottom)
    {
        if (_whole is not { Picture: var whole } || ReferenceEquals(_whole, _shown))
        {
            return;
        }

        var panel = context.Panel;
        if (right <= left || bottom <= top)
        {
            (left, top, right, bottom) = (0, 0, 0, 0);
        }
        else if (left <= 0 && top <= 0 && right >= panel.Width && bottom >= panel.Height)
        {
            return;
        }

        _ = whole.Request(context.Images);
        Clipped(0, 0, panel.Width, top, view);
        Clipped(0, bottom, panel.Width, panel.Height, view);
        Clipped(0, top, left, bottom, view);
        Clipped(right, top, panel.Width, bottom, view);
        context.ClipToPanel();

        void Clipped(int x0, int y0, int x1, int y1, in PictureView now)
        {
            if (x1 > x0 && y1 > y0)
            {
                context.List.SetClip(panel.Left + x0, panel.Top + y0, x1 - x0, y1 - y0);
                _ = whole.Draw(context.List, panel.Left, panel.Top, now);
            }
        }
    }

    /// <summary>
    /// Finds the pixel of the picture shown under a pixel of the frame (design §6.3 "密度で描いている層").
    /// </summary>
    /// <param name="view">The frame's view.</param>
    /// <param name="along">The frame's pixel along x, from the panel's edge.</param>
    /// <param name="across">The frame's pixel along y, from the panel's edge.</param>
    /// <param name="bin">The pixel.</param>
    /// <returns><see langword="false"/> where nothing is drawn.</returns>
    public bool TryBin(in PictureView view, double along, double across, out PictureBin bin)
    {
        bin = default;
        if (Shown is not { } picture || !picture.TryPlace(view, out var x, out var y))
        {
            return false;
        }

        var flipped = picture.View.Flipped;
        var (px, py) = flipped ? (across, along) : (along, across);
        var (u, v) = (Math.Floor((px - x.Offset) / x.Scale), Math.Floor((py - y.Offset) / y.Scale));
        if (!(u >= 0 && u < picture.Width && v >= 0 && v < picture.Height))
        {
            return false;
        }

        var at = ((int)v * picture.Width) + (int)u;
        if (picture.Series[at] == ViewPicture.NoSeries)
        {
            return false;
        }

        var (alongAxis, acrossAxis) = flipped ? (y, x) : (x, y);
        var (a, c) = flipped ? (v, u) : (u, v);
        bin = new PictureBin(
            picture.Series[at],
            picture.Values.Length > 0 ? picture.Values[at] : double.NaN,
            alongAxis.Offset + (alongAxis.Scale * a),
            alongAxis.Offset + (alongAxis.Scale * (a + 1)),
            acrossAxis.Offset + (acrossAxis.Scale * c),
            acrossAxis.Offset + (acrossAxis.Scale * (c + 1))
        );
        return true;
    }

    /// <summary>
    /// Gives everything up. A picture being made ends soon after, on the workers; one made of columns, which may be freed
    /// next, is waited for, a few milliseconds.
    /// </summary>
    public void Release()
    {
        if (_job is { } job)
        {
            _job = null;
            job.Painter.Cancel();
            if (job.Painter.ReadsColumns)
            {
                // A failure of a picture that nobody sees is nobody's.
                ((IAsyncResult)job.Task).AsyncWaitHandle.WaitOne();
            }

            _ = job.Task.Exception;
        }

        Forget(_shown);
        Forget(_next);
        Forget(_whole);
        (_shown, _next, _whole) = (null, null, null);
        _spares.Clear();
    }

    // The whole pixels of a panel's side that a span covers.
    private static (int From, int To) Inner(double from, double to, int size)
    {
        var first = (int)Math.Clamp(Math.Ceiling(from - 1e-6), 0, size);
        return (first, Math.Max(first, (int)Math.Clamp(Math.Floor(to + 1e-6), 0, size)));
    }

    private void Take(Job job)
    {
        if (job.Painter.IsCanceled)
        {
            _spares.Push(job.Picture);
            return;
        }

        var made = new Made(job.Picture, job.State);
        if (job.IsWhole)
        {
            var old = _whole;
            _whole = made;
            GiveUp(old);
        }

        if (!job.IsAside)
        {
            var old = _next;
            _next = made;
            GiveUp(old);
        }
    }

    // Lets go of a picture once none of the three is it.
    private void GiveUp(Made? made)
    {
        if (made is null || ReferenceEquals(made, _shown) || ReferenceEquals(made, _next) || ReferenceEquals(made, _whole))
        {
            return;
        }

        Forget(made);
        _spares.Push(made.Picture);
    }

    private void Forget(Made? made)
    {
        if (made is not null)
        {
            _cache?.ForgetPicture(made.Picture);
        }
    }

    private sealed record Made(ViewPicture Picture, long State)
    {
        public bool Is(in PictureView view, long state) => State == state && Picture.View == view;
    }

    private sealed record Job(ViewPicture Picture, long State, bool IsWhole, bool IsAside, PicturePainter Painter, Task Task)
    {
        public bool Is(in PictureView view, long state) => State == state && Picture.View == view;
    }
}

/// <summary>A pixel of a picture as a hit test answers with it (design §6.3 "密度で描いている層"), its edges in the frame's pixels from the panel's.</summary>
/// <param name="Series">The series drawn last in it.</param>
/// <param name="Value">Its value, or NaN for a picture without values.</param>
/// <param name="Along0">The first edge along x.</param>
/// <param name="Along1">The second edge along x.</param>
/// <param name="Across0">The first edge along y.</param>
/// <param name="Across1">The second edge along y.</param>
internal readonly record struct PictureBin(int Series, double Value, double Along0, double Along1, double Across0, double Across1);
