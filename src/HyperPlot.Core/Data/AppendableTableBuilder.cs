using System.Numerics;

namespace HyperPlot;

/// <summary>Adds the columns of an <see cref="AppendableTable"/> (design §3.5). Make one with <see cref="AppendableTable.Create"/>.</summary>
public sealed class AppendableTableBuilder
{
    private readonly List<string> _names = [];
    private readonly List<Func<RowCounter, (Column Column, IAppendStorage? Storage)>> _columns = [];
    private KeptRows? _kept;
    private bool _built;

    internal AppendableTableBuilder() { }

    /// <summary>Adds a column whose values each append gives.</summary>
    /// <typeparam name="T">The element type: <see cref="float"/>, <see cref="double"/>, <see cref="int"/>, <see cref="long"/>, or <see cref="byte"/>.</typeparam>
    /// <param name="name">The column's name: not empty, and not a name already added (compared ordinally).</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or already added.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    /// <exception cref="NotSupportedException"><typeparamref name="T"/> is another number type.</exception>
    public AppendableTableBuilder Add<T>(string name)
        where T : unmanaged, INumber<T>
    {
        ColumnElement<T>.Validate();
        return Add(name, rows =>
        {
            var storage = new AppendColumnStorage<T>(rows.Kept);
            return (new Column<T>(storage, rows), storage);
        });
    }

    /// <summary>Adds an evenly spaced column that grows with the rows and takes no values, as <see cref="Column.Uniform(double, double, long)"/> makes.</summary>
    /// <param name="name">The column's name: not empty, and not a name already added (compared ordinally).</param>
    /// <param name="start">The first value.</param>
    /// <param name="step">The difference between neighbors. Finite and greater than 0.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or already added.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="start"/> is not finite, or <paramref name="step"/> is not finite and greater than 0.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public AppendableTableBuilder AddUniform(string name, double start, double step) => AddUniform(name, Column.Uniform(start, step, 0));

    /// <summary>
    /// Adds an evenly spaced column of integers that grows with the rows and takes no values, as
    /// <see cref="Column.UniformInteger(long, long, long)"/> makes: date-time ticks or nanoseconds.
    /// </summary>
    /// <param name="name">The column's name: not empty, and not a name already added (compared ordinally).</param>
    /// <param name="start">The first value.</param>
    /// <param name="step">The difference between neighbors. Greater than 0.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or already added.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="step"/> is not greater than 0.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public AppendableTableBuilder AddUniformInteger(string name, long start, long step) => AddUniform(name, Column.UniformInteger(start, step, 0));

    /// <summary>
    /// Makes the table keep only its newest rows (design §3.5): from the commit that brings one more, the oldest is no longer
    /// drawn, selected, or read. Rows keep their numbers, which count from the first row ever appended and are not used again;
    /// an evenly spaced column's value belongs to the number.
    /// </summary>
    /// <remarks>
    /// Each stored column takes memory for the rows and up to two chunks of <see cref="Column.ChunkLength"/> more, and a plot
    /// that still draws or indexes older rows keeps theirs until it is done.
    /// </remarks>
    /// <param name="rows">The number of rows to keep, 1 or more.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="rows"/> is less than 1.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Build"/> was called.</exception>
    public AppendableTableBuilder KeepLatest(long rows)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);
        ThrowIfBuilt();
        _kept = new KeptRows(rows);
        return this;
    }

    /// <summary>Makes the table, with no rows. The builder cannot be used afterwards.</summary>
    /// <returns>The table.</returns>
    /// <exception cref="InvalidOperationException">No column was added, or <see cref="Build"/> was called before.</exception>
    public AppendableTable Build()
    {
        ThrowIfBuilt();
        if (_columns.Count == 0)
        {
            throw new InvalidOperationException("A table that grows needs a column.");
        }

        _built = true;
        return new AppendableTable([.. _names], [.. _columns], _kept);
    }

    private AppendableTableBuilder AddUniform(string name, UniformColumn column) => Add(name, rows => (column.Pin(rows), null));

    private AppendableTableBuilder Add(string name, Func<RowCounter, (Column Column, IAppendStorage? Storage)> column)
    {
        ArgumentNullException.ThrowIfNull(name);
        ThrowIfBuilt();
        DataTableBuilder.CheckName(_names, name);
        _names.Add(name);
        _columns.Add(column);
        return this;
    }

    private void ThrowIfBuilt()
    {
        if (_built)
        {
            throw new InvalidOperationException("The table was built; start another with AppendableTable.Create.");
        }
    }
}
