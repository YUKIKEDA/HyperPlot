namespace HyperPlot;

/// <summary>The jobs of a build of <see cref="PointEncodings"/>, in their order.</summary>
internal enum PointEncodingJob
{
    /// <summary>The single job that starts a build: it takes the memory of the codes.</summary>
    Allocate,

    /// <summary>A unit that writes the codes of a run of the points.</summary>
    Write,

    /// <summary>The single job after the last code: it chooses the tiles of the means.</summary>
    EndWrite,

    /// <summary>A unit of a level of the tiles of the means.</summary>
    Means,

    /// <summary>The single job after a level of the tiles of the means.</summary>
    EndMeanLevel,

    /// <summary>The single job that publishes the codes and the tiles.</summary>
    Publish,
}
