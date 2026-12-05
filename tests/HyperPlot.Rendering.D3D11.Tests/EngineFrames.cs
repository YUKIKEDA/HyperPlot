using System.Diagnostics;
using HyperPlot.Interaction;

namespace HyperPlot.Rendering.D3D11.Tests;

/// <summary>The engines' frames of the tests on WARP.</summary>
internal static class EngineFrames
{
    /// <summary>
    /// Draws a frame of the engine, again while the engine skips its tick (design §7.1 "tick を飛ばす": WARP may not have
    /// finished two outermost frames yet), so that what the test reads after it is that frame's; fails after 60 s.
    /// </summary>
    public static void Draw(PlotEngine engine)
    {
        var clock = Stopwatch.StartNew();
        engine.RenderFrame();
        while (engine.LastFrameSkipped)
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), "The engine skipped its ticks for 60 s.");
            engine.RenderFrame();
        }
    }
}
