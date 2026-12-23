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

    private sealed class HeldPainter : PicturePainter
    {
        public TaskCompletionSource End { get; } = new();

        public override bool HasValues => false;

        public override bool ReadsColumns => false;

        public override Task Paint(ViewPicture picture) => End.Task;
    }
}
