namespace HyperPlot;

/// <summary>
/// The predicted time of drawing elements one by one in a frame (design §5.5.3 "塗る画素と記録の時間", Issue #829): the GPU's,
/// at the reference machine's speed and past the fixed term of <see cref="PredictedTime.Fixed"/>, and that of the frame's own
/// thread, which records them.
/// </summary>
/// <param name="Gpu">The GPU's time, in ms.</param>
/// <param name="Cpu">The recording's time, in ms.</param>
internal readonly record struct ElementCost(double Gpu, double Cpu)
{
    public static ElementCost operator +(ElementCost a, ElementCost b) => new(a.Gpu + b.Gpu, a.Cpu + b.Cpu);
}
