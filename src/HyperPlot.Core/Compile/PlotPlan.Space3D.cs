using HyperPlot.Rendering;

namespace HyperPlot;

/// <content>The plan's part for the three-dimensional cartesian coordinate system (design §13.2, row K1): its checks, its learning, and its recording.</content>
internal sealed partial class PlotPlan
{
    // The z scale of a spec that gives none: one node, so that a plot drawn again compares it with itself.
    private static readonly ScaleSpec DefaultZ = Scale.Linear();

    /// <summary>
    /// Throws unless a spec's z channels, z scale, and layers go with its coordinate system (Issue #509 Decision 9 and Issue
    /// #470 Decision 13): three dimensions take point and line layers with a Z and no stat, on primary scales; every
    /// other system takes no Z and no ScaleZ. The columns' references are checked already, and that points and lines take no
    /// position.
    /// </summary>
    private static void CheckSpace(PlotSpec plot)
    {
        if (plot.Coord is not Cartesian3DCoordSpec)
        {
            if (plot.ScaleZ is not null)
            {
                throw new ArgumentException(
                    "The spec has a ScaleZ, and its coordinate system is not three-dimensional; set Coord.Cartesian3D(), or leave ScaleZ null (design §13.2)."
                );
            }

            for (var i = 0; i < plot.Layers.Count; i++)
            {
                if (LayerPlan.ZOf(plot.Layers[i]) is not null)
                {
                    throw new ArgumentException(
                        $"Layer {i} has a Z, and the coordinate system is not three-dimensional; set Coord.Cartesian3D(), or leave Z null (design §13.2)."
                    );
                }
            }

            return;
        }

        if (plot.ScaleX2 is not null || plot.ScaleY2 is not null)
        {
            throw new ArgumentException(
                $"The spec has a {(plot.ScaleX2 is not null ? "ScaleX2" : "ScaleY2")}, and its coordinate system is three-dimensional, which takes no secondary scale (design §13.2)."
            );
        }

        for (var i = 0; i < plot.Layers.Count; i++)
        {
            var layer = plot.Layers[i];
            if (layer is not (PointLayerSpec or LineLayerSpec))
            {
                throw new ArgumentException(
                    $"Layer {i} is a {layer.GetType().Name}, and the coordinate system is three-dimensional, which takes point and line layers (design §13.2)."
                );
            }

            if (LayerPlan.ZOf(layer) is null)
            {
                throw new ArgumentException(
                    $"Layer {i} has no Z, and the coordinate system is three-dimensional; give the layer one (design §13.2)."
                );
            }

            if (layer.SecondaryX || layer.SecondaryY)
            {
                throw new ArgumentException(
                    $"Layer {i} lies on a secondary scale, and the coordinate system is three-dimensional, which takes none (design §13.2)."
                );
            }

            if (layer.Stat is not null)
            {
                throw new ArgumentException(
                    $"The Stat of layer {i} is a {layer.Stat.GetType().Name}, and the coordinate system is three-dimensional, which takes none (design §13.2)."
                );
            }

            if (layer is PointLayerSpec { Draw: PointDraw.Density })
            {
                throw new ArgumentException(
                    $"Layer {i} asks for a density, and the coordinate system is three-dimensional, where points are drawn as points only (design §13.2)."
                );
            }
        }
    }

    /// <summary>
    /// Throws unless a scale of three dimensions is one of row G2's or a band scale, has no side and no secondary axis, and
    /// reads columns it maps (design §4.8, §13.2): categories of one order on a band scale, numbers on a continuous one, and
    /// integers on a time scale. x, y, and z take the same kinds (requirement K-1).
    /// </summary>
    private static void CheckSpaceScale(PlotSpec plot, ScaleSpec scale, ScaleSpec? previous, int axis)
    {
        if (scale is not (ContinuousScaleSpec or BandScaleSpec))
        {
            throw new ArgumentException(
                $"The {ScaleName(axis)} is a {scale.GetType().Name}; the plot compiles row G2's position scales and band scales."
            );
        }

        if (SideOf(scale) is not null || scale is ContinuousScaleSpec { SecondaryAxis: not null })
        {
            throw new ArgumentException(
                $"The {ScaleName(axis)} has a side or a secondary axis, and the coordinate system is three-dimensional; the camera chooses the box's edges that carry the axes (design §13.2)."
            );
        }

        // A node drawn last time was checked then: it is immutable, and a user's Forward runs once a node (design §4.2).
        if (previous is null || previous.Id != scale.Id)
        {
            (scale as BandScaleSpec)?.Validate();
            (scale as ContinuousScaleSpec)?.CheckGivenDomain();
        }

        CategoricalColumn? first = null;
        for (var i = 0; i < plot.Layers.Count; i++)
        {
            var reference = SpaceChannel(plot.Layers[i], axis);
            var column = reference.Column;
            if (column is CategoricalColumn categories)
            {
                if (scale is not BandScaleSpec)
                {
                    throw new ArgumentException(
                        $"The {"xyz"[axis]} column \"{plot.Data.GetName(reference.Index)}\" of layer {i} is a CategoricalColumn, and the {ScaleName(axis)} is a {scale.GetType().Name}; categories go on a band scale (Scale.Band)."
                    );
                }

                first ??= categories;
                if (!first.SameCategories(categories))
                {
                    throw new ArgumentException(
                        $"The {"xyz"[axis]} column \"{plot.Data.GetName(reference.Index)}\" of layer {i} has other categories than the first layer's; the layers of a band scale share one order of categories."
                    );
                }
            }
            else if (scale is BandScaleSpec)
            {
                throw new ArgumentException(
                    $"The {"xyz"[axis]} column \"{plot.Data.GetName(reference.Index)}\" of layer {i} is a {column.KindName}, and the {ScaleName(axis)} is a band scale, which reads a CategoricalColumn."
                );
            }
            else if (scale is TimeScaleSpec && column is not (Column<long> or UniformColumn { IsInteger: true }))
            {
                throw new ArgumentException(
                    $"The {ScaleName(axis)} is a time scale, and the column \"{plot.Data.GetName(reference.Index)}\" is a {column.KindName}, not a long date-time column."
                );
            }
        }
    }

    /// <summary>Learns the three domains of every panel (design §4.2, §4.5): a shared axis once from every panel, a free one a panel each.</summary>
    private void LearnSpace(PlotSpec spec)
    {
        for (var axis = 0; axis < 3; axis++)
        {
            var scale = SpaceScale(spec, axis);
            var free = _facet?.Arrangement.FreeOf(axis, scale) == true;
            for (var p = 0; p < _panels.Length; p++)
            {
                var domain =
                    scale is BandScaleSpec band ? BandAxis.Domain(band, SpaceCategories(spec, axis)?.CategoryCount ?? 0)
                    : free || p == 0
                        ? Learn(
                            spec,
                            (ContinuousScaleSpec)scale,
                            SpaceTransform(axis),
                            ofX: axis == 0,
                            secondary: false,
                            free ? _panels.AsSpan(p, 1) : _panels,
                            ofZ: axis == 2
                        )
                    : axis == 0 ? _panels[0].LearnedX
                    : axis == 1 ? _panels[0].LearnedY
                    : _panels[0].LearnedZ;
                switch (axis)
                {
                    case 0:
                        _panels[p].LearnedX = domain;
                        break;
                    case 1:
                        _panels[p].LearnedY = domain;
                        break;
                    default:
                        _panels[p].LearnedZ = domain;
                        break;
                }
            }
        }
    }

    /// <summary>Returns what the guides take besides x and y.</summary>
    private SpaceAxes3D SpaceAxes(PlotSpec spec) =>
        new(_zTransform, SpaceScale(spec, 2), BandCategories(spec, axis: 1), BandCategories(spec, axis: 2));

    /// <summary>
    /// Records a panel's layers in its box (design §13.2 "行 K1"): their rows cut at the box, projected by the panel's
    /// transform, and tested against the depth of those before them. The faces and the grid are behind them already, and the
    /// axes come after them.
    /// </summary>
    private void RecordSpace(PlotSpec spec, PlotPanel panel, PanelGuide guide, in BoxPlacement3D box)
    {
        var (x, y, z) = (SpaceAxis(spec, 0, panel.X), SpaceAxis(spec, 1, panel.Y), SpaceAxis(spec, 2, panel.Z));
        _context.Space.Begin(x, y, z);
        _list.SetTransform(
            BoxTransform3D.Create(
                box.Camera,
                box.Extent,
                new BoxTransform3D.Axis(panel.X, Descends(spec, 0)),
                new BoxTransform3D.Axis(panel.Y, Descends(spec, 1)),
                new BoxTransform3D.Axis(panel.Z, Descends(spec, 2)),
                box.Left,
                box.Top,
                box.Width,
                box.Height
            )
        );

        // No selection stands on a panel in three dimensions (Issue #509 Decision 27).
        _context.Highlight = 0;
        _context.BeginSpace(_scale, (guide.Left, guide.Top, guide.Width, guide.Height));
        RecordLayers(panel, spec.Theme.Palette, flipped: false);
    }

    private SpaceAxis3D SpaceAxis(PlotSpec spec, int axis, in ScaleRange domain) =>
        SpaceScale(spec, axis) switch
        {
            // A band axis holds its reverse in its positions (design §4.2, row G7b).
            BandScaleSpec b => new(null, domain, false, new BandAxis(SpaceCategories(spec, axis)?.CategoryCount ?? 0, b.PaddingInner, b.Reverse)),
            ContinuousScaleSpec c => new(SpaceTransform(axis), domain, c.Clamp, null),
            _ => throw new InvalidOperationException("A checked scale is continuous or a band."),
        };

    private static bool Descends(PlotSpec spec, int axis) => SpaceScale(spec, axis) is ContinuousScaleSpec { Reverse: true };

    /// <summary>Returns the z scale of a spec in three dimensions: the one it gives, or a linear one.</summary>
    internal static ScaleSpec ZScale(PlotSpec spec) => spec.ScaleZ ?? DefaultZ;

    private static ScaleSpec SpaceScale(PlotSpec spec, int axis) =>
        axis switch
        {
            0 => spec.ScaleX,
            1 => spec.ScaleY,
            _ => ZScale(spec),
        };

    private IScale? SpaceTransform(int axis) =>
        axis switch
        {
            0 => _xTransform,
            1 => _yTransform,
            _ => _zTransform,
        };

    private static string ScaleName(int axis) =>
        axis switch
        {
            0 => "ScaleX",
            1 => "ScaleY",
            _ => "ScaleZ",
        };

    /// <summary>Returns a channel of a layer that <see cref="CheckSpace"/> passed: 0 for x, 1 for y, and 2 for z.</summary>
    private static ColumnRef SpaceChannel(LayerSpec layer, int axis) =>
        (layer, axis) switch
        {
            (PointLayerSpec p, 0) => p.X,
            (PointLayerSpec p, 1) => p.Y,
            (LineLayerSpec l, 0) => l.X,
            (LineLayerSpec l, 1) => l.Y,
            _ => LayerPlan.ZOf(layer)!.Value,
        };

    private static CategoricalColumn? BandCategories(PlotSpec spec, int axis) =>
        SpaceScale(spec, axis) is BandScaleSpec ? SpaceCategories(spec, axis) : null;

    /// <summary>Returns the categories of an axis over a band scale: the first layer's, which the others share. Null without a layer.</summary>
    private static CategoricalColumn? SpaceCategories(PlotSpec spec, int axis) =>
        spec.Layers.Count == 0 ? null : SpaceChannel(spec.Layers[0], axis).Column as CategoricalColumn;
}
