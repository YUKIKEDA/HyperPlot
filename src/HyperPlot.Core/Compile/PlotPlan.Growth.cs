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

    // For each layer, the number of the group it is replaced with (design §4.8 "伸びる表", Issue #499 decision 44), or 0 for none.
    private int[] _groups = [];

    // The number of the last look for layers to make for more rows: those it starts, start together.
    private long _growths;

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
    /// still replaces what is drawn. The layers of a group start together, over the same rows, once none of them is made or
    /// stands by; one of them with no new rows too, whose codes the others' rows change.
    /// </summary>
    private void StartGrowth(PlotSpec spec)
    {
        _growths++;
        for (var i = 0; i < _pins.Length; i++)
        {
            if (_pins[i] is not { } pin || _remakes[i] is not null || _standby[i] is not null || !Starts(i))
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

            (pin.Next, next.Layer, next.Growth) = (next, grown.Layers[i], _growths);
            _remakes[i] = new LayersMaking(this, grown, buildFacet: false, i);
            _store.Makings.Post(_remakes[i]!);
        }
    }

    /// <summary>
    /// Returns whether a layer that is not being made is to be made for the frame's rows: it has new ones, or one of its group
    /// has, and none of the group is still made or standing by from before.
    /// </summary>
    private bool Starts(int layer)
    {
        var pin = _pins[layer]!;
        var starts = HasNew(pin);
        if (_groups[layer] == 0 || RowsRead <= pin.Failed)
        {
            return starts;
        }

        for (var i = 0; i < _groups.Length; i++)
        {
            if (_groups[i] != _groups[layer])
            {
                continue;
            }

            if ((_remakes[i] is not null || _standby[i] is not null) && _pins[i]!.Next?.Growth != _growths)
            {
                return false;
            }

            starts |= HasNew(_pins[i]!);
        }

        return starts;

        bool HasNew(LayerPin of) => RowsRead > Math.Max(of.Rows, of.Failed);
    }

    /// <summary>
    /// Finds the layers that are replaced together (design §4.8 "伸びる表", Issue #499 decision 44): those with pins that learn
    /// the same color or size scale, when one is a point layer, whose codes a swap of another would have made again. A layer
    /// that learns both joins the layers of both. One that still follows the frame's rows has no codes, and is in none.
    /// </summary>
    private void FindGroups()
    {
        if (_groups.Length != _pins.Length)
        {
            _groups = new int[_pins.Length];
        }

        const int ByColor = 1;
        const int BySize = 2;
        var (joined, codes) = (false, 0);
        for (var i = 0; i < _groups.Length; i++)
        {
            var layer = _pinned!.Layers[i];
            var learned = 0;
            if (_pins[i] is not null && !(LayerPlan.TakesAnIndex(layer) && RowsRead <= LayerPlan.MaxElements))
            {
                learned |= Color?.Inner is { } color && Learns(color) && (layer.ColorBy ?? layer.FillBy) is not null ? ByColor : 0;
                learned |= Color?.Inner is { } cells && Learns(cells) && layer.Stat is Bin2DStatSpec ? ByColor : 0;
                learned |= Size is { } size && Learns(size.Inner) && layer is PointLayerSpec { SizeBy: not null } ? BySize : 0;
            }

            _groups[i] = learned;
            joined |= learned == (ByColor | BySize);
            codes |= layer is PointLayerSpec ? learned : 0;
        }

        for (var i = 0; i < _groups.Length; i++)
        {
            _groups[i] =
                joined && _groups[i] != 0 ? ByColor | BySize
                : (_groups[i] & codes) != 0 ? _groups[i]
                : 0;
        }
    }

    /// <summary>
    /// Returns the layer that will be at a position once the one that stands by at <paramref name="ahead"/> is swapped in: its
    /// own and those of its group; null for a layer that stays, and for -1.
    /// </summary>
    private LayerSpec? LayerAhead(int layer, int ahead) =>
        ahead >= 0 && (layer == ahead || (_groups[ahead] != 0 && _groups[layer] == _groups[ahead])) ? _pins[layer]?.Next?.Layer : null;

    /// <summary>
    /// Returns whether a layer that could be swapped in waits for its group (Issue #499 decision 44): until each of the group
    /// that is made or stands by can be, for at most <see cref="Trial.Longest"/> from when the first could.
    /// </summary>
    private bool WaitsForGroup(int layer)
    {
        if (Waits || layer >= _groups.Length || _groups[layer] == 0 || _pins[layer]!.Next is null || _trials[layer].Fails)
        {
            return false;
        }

        var tick = _context.Images.Tick;
        var waits = false;
        for (var i = 0; i < _groups.Length; i++)
        {
            if (_groups[i] != _groups[layer] || _pins[i]!.Next is null || _trials[i].Fails)
            {
                continue;
            }

            if (!_trials[i].IsNow)
            {
                waits = true;
            }
            else if (_trials[i].Since is { } since && tick.Time.GetElapsedTime(since, tick.Now) > Trial.Longest)
            {
                return false;
            }
        }

        return waits;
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

        /// <summary>Gets or sets the look that started the making over the pin.</summary>
        public long Growth { get; set; }

        /// <summary>Gets or sets the pin the layer being made, or standing by, was made over.</summary>
        public LayerPin? Next { get; set; }

        /// <summary>Gets or sets the rows the last making failed for, or -1.</summary>
        public long Failed { get; set; } = -1;
    }
}
