namespace HyperPlot;

/// <summary>What the encodings of a scatter layer's points are made from (design §5.5.2 "行 R3d2 のエンコードの列").</summary>
/// <param name="Color">The column of the colors, a column of numbers, or <see langword="null"/>.</param>
/// <param name="Size">The column of the sizes, a column of numbers, or <see langword="null"/>.</param>
/// <param name="Map">The scales: a color scale exactly with a color column, and a size scale exactly with a size column.</param>
internal readonly record struct PointEncodingInput(Column? Color, Column? Size, PointEncodingMap Map);
