namespace HyperPlot;

/// <content>
/// The rows a frame draws of a table that grows (design §3.5, §4.8 "伸びる表"). The plan compiles the application's spec over
/// pins of its table: the same columns, as long as the plan says. A layer that reads whole buckets follows the rows frame by
/// frame; one that computes over all its rows keeps the pin it was made over until the one made for more rows is ready.
/// </content>
internal sealed partial class PlotPlan
{
    // The application's spec over a table that grows and what the plan compiles instead of it; null for any other table.
    private PlotSpec? _source;
    private PlotSpec? _pinned;

    // The pin the layers that follow share. Its counter moves only while no making of every layer reads it.
    private DataTable? _follow;

    // Each layer's own pin, or null for a layer that follows.
    private LayerPin?[] _pins = [];

    /// <summary>Gets the number of rows the last compile read from the spec's table, if it grows: what its frame draws.</summary>
    internal long RowsRead { get; private set; }

    /// <summary>Gets a value indicating whether rows were committed since the last compile. Reads one count.</summary>
    internal bool HasNewRows => _source is not null && _source.Data.Length != RowsRead;

    /// <summary>
    /// Returns the spec to compile for a frame: the application's as it is, or over pins of its table when that grows. The same
    /// spec gives the same nodes until a layer takes a new pin, so that a frame of new rows alone compiles nothing again and
    /// allocates nothing.
    /// </summary>
    private PlotSpec PinRows(PlotSpec spec, long? rows)
    {
        if (spec.Data?.Rows is null || spec.Layers is null)
        {
            (_source, _pinned, _follow, _pins) = (null, null, null, []);
            return spec;
        }

        RowsRead = rows ?? spec.Data.Length;
        if (!ReferenceEquals(spec, _source))
        {
            Pin(spec);
        }

        if (_whole is null)
        {
            FollowRows();
        }

        for (var i = 0; Waits && i < _pins.Length; i++)
        {
            // A render that waits draws every layer over the frame's rows: a new pin is new data, made before it returns.
            if (_pins[i] is { } pin && pin.Rows < RowsRead)
            {
                _pins[i] = new LayerPin(spec.Data, RowsRead);
                Repin(i);
            }
        }

        return _pinned!;
    }

    /// <summary>Returns a spec over a pin of its table at the rows there now, for a check outside a frame; another table's as it is.</summary>
    private static PlotSpec AtOnce(PlotSpec spec) =>
        spec.Data?.Rows is null || spec.Layers is null ? spec : Over(spec, _ => null, spec.Data.Pin(new RowCounter(spec.Data.Length)));

    /// <summary>Makes the pins of a new spec: the ones of the spec before where the layer computes the same over the same columns.</summary>
    private void Pin(PlotSpec spec)
    {
        var layers = spec.Layers;
        var kept = _source is { } before && ReferenceEquals(before.Data, spec.Data) && before.Layers.Count == layers.Count ? before.Layers : null;
        if (kept is null)
        {
            _follow = spec.Data.Pin(new RowCounter(RowsRead));
        }

        var pins = new LayerPin?[layers.Count];
        for (var i = 0; i < pins.Length; i++)
        {
            var layer = layers[i];
            if (
                kept is not null
                && layer is not null
                && Pins(kept[i]) == Pins(layer)
                && !LayerPlan.ChannelsDiffer(kept[i], layer, _previousChannels, _channels)
            )
            {
                pins[i] = _pins[i];
            }
            else if (layer is not null && Pins(layer))
            {
                pins[i] = new LayerPin(spec.Data, RowsRead);
            }
        }

        (_source, _pins) = (spec, pins);
        _pinned = Over(spec, i => pins[i]?.Table, _follow!);
    }

    /// <summary>Returns whether a layer has a pin of its own: it does not follow the rows, or stops when it takes an index.</summary>
    private static bool Pins(LayerSpec layer) => LayerPlan.TakesAnIndex(layer) || ComputesOverAll(layer);

    /// <summary>Returns whether a layer's elements come from all its rows (design §4.8 "伸びる表"): a stat's, or a stack's over a numeric x.</summary>
    private static bool ComputesOverAll(LayerSpec layer) => layer.Stat is not null || LayerPlan.Stacks(LayerPlan.PositionOf(layer));

    /// <summary>
    /// Moves the counters to the frame's rows: the pin of the layers that follow, and each point or element layer's while it is
    /// on the CPU path (design §5.5.2, §5.5.3). Such a layer that crosses 131,072 rows keeps its rows until its index is there and has something to draw.
    /// </summary>
    private void FollowRows()
    {
        _follow!.Rows!.Count = RowsRead;
        for (var i = 0; i < _pins.Length; i++)
        {
            if (_pins[i] is { } pin && LayerPlan.TakesAnIndex(_source!.Layers[i]) && RowsRead <= LayerPlan.MaxElements)
            {
                pin.Rows = RowsRead;
            }
        }
    }

    /// <summary>
    /// Starts making the layers that do not follow over the frame's rows, beside the ones drawn (Issue #297 Decision 3). One
    /// making a layer: rows that come while it runs or stands by wait for the next, so that a table that never stops growing
    /// still replaces what is drawn.
    /// </summary>
    private void StartGrowth(PlotSpec spec)
    {
        for (var i = 0; i < _pins.Length; i++)
        {
            if (_pins[i] is not { } pin || RowsRead <= Math.Max(pin.Rows, pin.Failed) || _remakes[i] is not null || _standby[i] is not null)
            {
                continue;
            }

            var next = new LayerPin(_source!.Data, RowsRead);
            var grown = WithLayer(spec, i, next.Table);
            try
            {
                LayerPlan.CheckRows(grown.Data, grown.Layers[i], i, grown.Coord);
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException)
            {
                // The table does not shrink: the layer is not tried again until its spec changes.
                pin.Failed = long.MaxValue;
                Fail(i, error);
                continue;
            }

            (pin.Next, next.Layer) = (next, grown.Layers[i]);
            _remakes[i] = new LayersMaking(this, grown, buildFacet: false, i);
            _store.Makings.Post(_remakes[i]!);
        }
    }

    /// <summary>Notes that the making for more rows failed, so that it is tried again only when still more come.</summary>
    private void GrowthFailed(int layer)
    {
        if (layer < _pins.Length && _pins[layer] is { Next: { } next } pin)
        {
            (pin.Failed, pin.Next) = (next.Rows, null);
        }
    }

    /// <summary>Takes the pin of the layer that just replaced the drawn one into the spec the plan compiles.</summary>
    private void TakeGrowth(int layer)
    {
        if (layer < _pins.Length && _pins[layer]?.Next is { } next)
        {
            _pins[layer] = next;
            Repin(layer);
        }
    }

    private void Repin(int layer) => _pinned = WithLayer(_pinned!, layer, _pins[layer]!.Table);

    /// <summary>Returns the compiled spec with the application's layer at a position over another pin.</summary>
    private PlotSpec WithLayer(PlotSpec pinned, int layer, DataTable table) =>
        pinned with
        {
            Layers = [.. pinned.Layers.Select((l, i) => i == layer ? Over(_source!.Data, _source.Layers[i], table) : l)],
        };

    /// <summary>Returns a spec over a pin of its table, and each layer over its own pin if it has one.</summary>
    private static PlotSpec Over(PlotSpec spec, Func<int, DataTable?> own, DataTable shared) =>
        spec with
        {
            Data = shared,
            Layers = [.. spec.Layers.Select((layer, i) => layer is null ? null! : Over(spec.Data, layer, own(i) ?? shared))],
        };

    // A reference to another table stays, for the check to refuse.
    private static LayerSpec Over(DataTable data, LayerSpec layer, DataTable pin) =>
        FacetData.Remap(layer, r => ReferenceEquals(r.TableOrNull, data) ? new ColumnRef(pin, r.Index) : r);

    /// <summary>The rows one layer draws of a table that grows: a pin of its own.</summary>
    private sealed class LayerPin(DataTable data, long rows)
    {
        public DataTable Table { get; } = data.Pin(new RowCounter(rows));

        public long Rows
        {
            get => Table.Rows!.Count;
            set => Table.Rows!.Count = value;
        }

        /// <summary>Gets or sets the layer over the pin, from its making on: what the scales learn from ahead of the swap; null before.</summary>
        public LayerSpec? Layer { get; set; }

        /// <summary>Gets or sets the pin the layer being made, or standing by, was made over.</summary>
        public LayerPin? Next { get; set; }

        /// <summary>Gets or sets the rows the last making failed for, or -1.</summary>
        public long Failed { get; set; } = -1;
    }
}
