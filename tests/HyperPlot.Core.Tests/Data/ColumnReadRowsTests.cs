using System.Runtime.InteropServices;

namespace HyperPlot.Tests;

/// <summary>Reads of a column's rows in any order (<see cref="Column.ReadRows"/>), for each kind of memory that holds the values.</summary>
public class ColumnReadRowsTests
{
    /// <summary>The values of rows in a random order are those of the array, whatever memory the column reads them from.</summary>
    /// <remarks>
    /// Preconditions:
    /// - 2^20 + 5,000 floats, so that the column has two chunks: in an array, in a copy whose chunks lie apart, and in a mapped
    ///   file. The value of row i is 3i + 1.
    ///
    /// Steps:
    /// - Read 4,000 random rows, and then the first row, the last one, and the two at the border of the chunks.
    ///
    /// Expected:
    /// - Each value is that of the row in the array.
    /// </remarks>
    [Theory]
    [InlineData("array")]
    [InlineData("native")]
    [InlineData("mapped")]
    public void ReadRows_OfEachKindOfMemory_GivesTheValuesOfTheRows(string kind)
    {
        const int Count = (1 << 20) + 5_000;
        var values = Enumerable.Range(0, Count).Select(i => (float)((3 * i) + 1)).ToArray();
        using var folder = new TempFolder();
        var path = Path.Combine(folder.Path, "values");
        if (kind == "mapped")
        {
            File.WriteAllBytes(path, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        }

        using var column = kind switch
        {
            "array" => Column.Wrap(values),
            "native" => Column.CopyToNative<float>(values),
            _ => Column.MapFile<float>(path),
        };
        var random = new Random(4);
        long[] rows = [.. Enumerable.Range(0, 4_000).Select(_ => (long)random.Next(Count)), 0, Count - 1, (1 << 20) - 1, 1 << 20];
        var read = new double[rows.Length];

        column.ReadRows(rows, read);

        Assert.Equal(rows.Select(row => (double)values[row]), read);
    }
}
