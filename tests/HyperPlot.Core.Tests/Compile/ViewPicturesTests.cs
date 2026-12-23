using HyperPlot.Rendering;

namespace HyperPlot.Tests;

/// <summary>The pictures of a panel while its view moves (design §5.5.3 "1 つの画面の密度").</summary>
public sealed class ViewPicturesTests
{
    /// <summary>
    /// A picture made for the frame's view is made to its end when the view moves on, one that shows the whole data too, so
    /// that a view that moves with every frame still gets pictures; only a picture made aside is given up for the view's.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A painter that ends when the test says so, started for a view of the whole data, for the frame or aside.
    ///
    /// Steps:
    /// - Ask for the picture of a wider view, as the next frame of a growing table does; then end the painter, and take what
    ///   it made.
    ///
    /// Expected:
    /// - No other picture may start meanwhile. The one for the frame is not given up, and is shown. The one aside is given up,
    ///   and nothing is shown.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Needs_AnotherView_GivesUpOnlyThePictureAside(bool isAside)
    {
        var pictures = new ViewPictures();
        var painter = new HeldPainter();
        pictures.Start(painter, View(100), state: 1, isWhole: true, isAside);
        Assert.False(pictures.Needs(View(101), 1));
        Assert.Equal(isAside, painter.IsCanceled);
        painter.End.SetResult();
        pictures.Step(new ResidencyCache(), waits: false);
        Assert.Equal(!isAside, pictures.Shows(View(100), 1));
        Assert.True(pictures.Needs(View(101), 1));
        pictures.Release();

        static PictureView View(double upper) =>
            new(
                new PictureAxis(new ScaleRange(0, 0, upper), Descending: false, 20, null, IsFree: false),
                new PictureAxis(new ScaleRange(0, 0, 1), Descending: false, 10, null, IsFree: false),
                Flipped: false
            );
    }

    /// <summary>
    /// Pictures that take several frames to send are shown, each after the one before it, when a new one is ready in every
    /// frame, and they pass a few arrays from one to the next.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Pictures of 2,048 × 1,280 pixels, 40 tiles each, of which a frame sends 15; a painter that ends at once. The picture
    ///   shown first is of the first view.
    ///
    /// Steps:
    /// - Draw 60 frames, the view another one in each: take what is made, and start the picture of the view when it is needed.
    ///
    /// Expected:
    /// - The picture shown changes at least every fourth frame, always to a later view. No more than four arrays of pixels are
    ///   ever made.
    /// </remarks>
    [Fact]
    public void Step_APictureReadyInEveryFrame_ShowsThemOneAfterAnother()
    {
        var (pictures, cache) = (new ViewPictures(), new ResidencyCache());
        var arrays = new HashSet<uint[]>(ReferenceEqualityComparer.Instance);
        var (shown, changed) = (-1.0, 0);
        for (var frame = 0; frame < 60; frame++)
        {
            cache.BeginFrame();
            var view = Wide(100 + frame);
            pictures.Step(cache, waits: false);
            if (pictures.Shown is { } picture)
            {
                var upper = picture.View.Along.Domain.Upper;
                Assert.True(upper >= shown);
                (shown, changed) = (upper, upper > shown ? frame : changed);
                Assert.InRange(frame - changed, 0, 3);
            }

            if (pictures.Needs(view, 1))
            {
                pictures.Start(new WholePainter(arrays), view, state: 1, isWhole: false, isAside: false);
            }

            cache.Sent();
        }

        Assert.True(changed >= 56);
        Assert.InRange(arrays.Count, 1, 4);
        pictures.Release();
    }

    /// <summary>
    /// A view that goes to and fro between the whole data and a part of it shows the whole data's picture again, and makes the
    /// part's in the arrays of the one before.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Pictures of 2,048 × 1,280 pixels, 40 tiles each, of which a frame sends 15; a painter that ends at once. Of the two
    ///   views one holds the whole data.
    ///
    /// Steps:
    /// - Draw 80 frames, five of one view and five of the other in turn, at one state for 40 frames and then at another one in
    ///   every tenth frame.
    ///
    /// Expected:
    /// - At the first state the picture of the whole data is made once. No more than four arrays of pixels are ever made.
    /// </remarks>
    [Fact]
    public void Needs_TheWholeDatasView_ShowsItsPictureAgain()
    {
        var (pictures, cache) = (new ViewPictures(), new ResidencyCache());
        var arrays = new HashSet<uint[]>(ReferenceEqualityComparer.Instance);
        var wholes = 0;
        for (var frame = 0; frame < 80; frame++)
        {
            cache.BeginFrame();
            var isWhole = frame % 10 < 5;
            var view = Wide(isWhole ? 100 : 50);
            var state = Math.Max(1, frame / 10);
            pictures.Step(cache, waits: false);
            if (pictures.Needs(view, state))
            {
                wholes += isWhole && state == 1 ? 1 : 0;
                pictures.Start(new WholePainter(arrays), view, state, isWhole, isAside: false);
            }

            cache.Sent();
        }

        Assert.Equal(1, wholes);
        Assert.InRange(arrays.Count, 1, 4);
        pictures.Release();
    }

    private static PictureView Wide(double upper) =>
        new(
            new PictureAxis(new ScaleRange(0, 0, upper), Descending: false, 2048, null, IsFree: false),
            new PictureAxis(new ScaleRange(0, 0, 1), Descending: false, 1280, null, IsFree: false),
            Flipped: false
        );

    /// <summary>Marks every tile of a picture as drawn at once, and keeps its array of pixels.</summary>
    private sealed class WholePainter(HashSet<uint[]> arrays) : PicturePainter
    {
        public override bool HasValues => false;

        public override bool ReadsColumns => false;

        public override Task Paint(ViewPicture picture)
        {
            _ = arrays.Add(picture.Pixels);
            for (var y = 0; y < picture.Height; y += 256)
            {
                for (var x = 0; x < picture.Width; x += 256)
                {
                    picture.Mark(x, y);
                }
            }

            return Task.CompletedTask;
        }
    }

    private sealed class HeldPainter : PicturePainter
    {
        public TaskCompletionSource End { get; } = new();

        public override bool HasValues => false;

        public override bool ReadsColumns => false;

        public override Task Paint(ViewPicture picture) => End.Task;
    }
}
