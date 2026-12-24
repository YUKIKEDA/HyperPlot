namespace HyperPlot;

/// <summary>How the values of one axis of a box in three dimensions reach the scale space (design §13.2, row K1).</summary>
/// <param name="Transform">The scale's transform, or null for linear, time, and band.</param>
/// <param name="Domain">The range the box shows.</param>
/// <param name="Clamp">Whether a value outside the range is drawn at its end.</param>
/// <param name="Band">The band axis when the scale is one, else null.</param>
internal readonly record struct SpaceAxis3D(IScale? Transform, ScaleRange Domain, bool Clamp, BandAxis? Band)
{
    /// <summary>
    /// Writes the values of a run of a column in the scale space, as differences from the domain's origin (design §3.6): a
    /// category at the middle of its band, and NaN for a missing one.
    /// </summary>
    /// <param name="column">The column.</param>
    /// <param name="first">The run's first row.</param>
    /// <param name="values">Takes the values: as long as the run.</param>
    /// <param name="data">Room for the run's values in data units, which a transform reads; not used without one.</param>
    public void Read(Column column, long first, Span<double> values, Span<double> data)
    {
        if (Band is { } band)
        {
            var categories = (CategoricalColumn)column;
            var middle = (band.Width / 2) - Domain.Origin;
            for (var i = 0; i < values.Length; i++)
            {
                var code = categories.GetCode(first + i);
                values[i] = code < 0 ? double.NaN : band.Position(code) + middle;
            }

            return;
        }

        if (Transform is null)
        {
            column.ReadDifferences(values, Domain.Origin, first);
        }
        else
        {
            // Not in place: IScale does not promise that its two spans may be the same.
            column.ReadDifferences(data, 0, first);
            Transform.Forward(data, values);
            for (var i = 0; i < values.Length; i++)
            {
                values[i] -= Domain.Origin;
            }
        }

        if (Clamp)
        {
            // An infinity is no value to put at an end: it breaks the line, as NaN does.
            for (var i = 0; i < values.Length; i++)
            {
                values[i] = double.IsFinite(values[i]) ? Math.Clamp(values[i], Domain.Lower, Domain.Upper) : double.NaN;
            }
        }
    }
}
