namespace HyperPlot;

/// <summary>What a layout in three dimensions takes besides x and y (design §13.2, row K1): the z transform and the categories of the band scales on y and z.</summary>
/// <param name="ZTransform">The z scale's transform, or null for linear, time, and band.</param>
/// <param name="ZScale">The z scale, the default one when the spec has none.</param>
/// <param name="YCategories">The categories of a band scale on y, else null.</param>
/// <param name="ZCategories">The categories of a band scale on z, else null.</param>
internal readonly record struct SpaceAxes3D(IScale? ZTransform, ScaleSpec ZScale, CategoricalColumn? YCategories, CategoricalColumn? ZCategories);
