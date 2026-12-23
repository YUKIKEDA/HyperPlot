namespace HyperPlot;

/// <summary>
/// What makes a picture of one view on the workers (design §5.5.3 "1 つの画面の密度"). <see cref="ViewPictures"/> starts it, shows
/// what it made, and moves the picture while the next one is made; it does not know what the painter draws.
/// </summary>
internal abstract class PicturePainter
{
    private volatile bool _isCanceled;

    /// <summary>Gets a value indicating whether the picture has a value a pixel beside its color.</summary>
    public abstract bool HasValues { get; }

    /// <summary>
    /// Gets a value indicating whether the picture is given up: the painter returns as soon as it sees it, and the frame does
    /// not show the picture.
    /// </summary>
    public bool IsCanceled => _isCanceled;

    /// <summary>Gets a value indicating whether the painter reads memory that it does not hold itself: giving it up waits for its end.</summary>
    public abstract bool ReadsColumns { get; }

    /// <summary>Gives the picture up. Any thread.</summary>
    public void Cancel() => _isCanceled = true;

    /// <summary>
    /// Makes the picture. It starts no work on the caller's thread but the first pass over the workers, writes every pixel of
    /// the picture unless it is given up, and gives back what it borrowed when it ends.
    /// </summary>
    /// <param name="picture">The picture, whose arrays hold anything.</param>
    /// <returns>A task that ends with the picture.</returns>
    public abstract Task Paint(ViewPicture picture);
}
