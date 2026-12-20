using System.Runtime.CompilerServices;

namespace HyperPlot.Tests;

/// <summary>
/// The pass of the categories' workers in parts, a job a part that takes the next chunk while one is left (design §5.5.3
/// "なめ方", §8.1, §10 G7b and R3e1 rows, Issue #798 Decision 7): row G7b's least and greatest y a category, and row R3e1's
/// four rows a category.
/// </summary>
[Collection("Large data")]
public sealed class CategoryPartsTests
{
    private const int Rows = (3 << 20) + 5;
    private const int Categories = 7;

    /// <summary>
    /// The number of parts follows the design's rule: the parts' 268,435,456 B (256 MiB), from 1 to the pool's workers, no
    /// more than the chunks (Issue #798 Decisions 4 and 7).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - None.
    ///
    /// Steps:
    /// - Count the parts of passes of cells of 32 B and 64 B over several categories, chunks, and workers.
    ///
    /// Expected:
    /// - The workers (15, 8, 1) for few categories; 4 for 1e6 cells of 64 B (268,435,456 ÷ 64,000,000); 2 for 2^22 cells of
    ///   32 B and 1 for one more; 1 for 2^24 cells of 64 B; 3 when there are 3 chunks; 1 when there is none.
    /// </remarks>
    [Fact]
    public void Count_FollowsThePartsBytesTheChunksAndTheWorkers()
    {
        Assert.Equal(15, CategoryParts.Count(10, 32, 954, 15));
        Assert.Equal(8, CategoryParts.Count(10, 32, 954, 8));
        Assert.Equal(1, CategoryParts.Count(10, 32, 954, 1));
        Assert.Equal(4, CategoryParts.Count(1_000_000, 64, 954, 15));
        Assert.Equal(2, CategoryParts.Count(1 << 22, 32, 954, 15));
        Assert.Equal(1, CategoryParts.Count((1 << 22) + 1, 32, 954, 15));
        Assert.Equal(1, CategoryParts.Count(1 << 24, 64, 954, 15));
        Assert.Equal(3, CategoryParts.Count(10, 32, 3, 15));
        Assert.Equal(1, CategoryParts.Count(10, 32, 0, 15));
    }

    /// <summary>A cell of a part has the bytes the count reads, and a part's cells start on a cache line.</summary>
    /// <remarks>
    /// Preconditions:
    /// - None.
    ///
    /// Steps:
    /// - Read the layout's size of each cell; make parts of several lengths and read their first cell's address.
    ///
    /// Expected:
    /// - 32 B for the extremes' cell and 64 B for the line's, as their Bytes; every address a multiple of 64.
    /// </remarks>
    [Fact]
    public void Parts_CellsHaveTheirBytesAndStartOnACacheLine()
    {
        Assert.Equal(CategoryExtremes.Cell.Bytes, Unsafe.SizeOf<CategoryExtremes.Cell>());
        Assert.Equal(CategoryCells.Cell.Bytes, Unsafe.SizeOf<CategoryCells.Cell>());
        foreach (var length in (int[])[0, 1, 3, 1000, 65_537])
        {
            using var extremes = new AlignedCells<CategoryExtremes.Cell>(length, CategoryExtremes.Cell.Empty);
            using var cells = new AlignedCells<CategoryCells.Cell>(length, CategoryCells.Cell.Empty);
            Assert.Equal(0, extremes.Address % 64);
            Assert.Equal(0, cells.Address % 64);
            Assert.All(cells.Span.ToArray(), cell => Assert.Equal(-1, cell.FirstRow));
        }
    }

    /// <summary>
    /// Whatever the number of parts and whichever chunks each takes, row G7b's extremes and row R3e1's cells equal a brute force over the rows in order.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 3 × 2^20 + 5 seeded rows (4 chunks) over 7 categories, the number −1 every 17th row and NaN every 13th, the y
    ///   rounded to 0.5 so that equal least and greatest values fall in different chunks and parts.
    ///
    /// Steps:
    /// - Run each pass with 1, 2, 3, and 8 parts (8 leaves jobs that find no chunk and make no part) and with the design's
    ///   number; one pass over the rows in order is the reference.
    ///
    /// Expected:
    /// - Each pass's result equals the reference: the first and the last row of a category with their y, and the first row
    ///   of its least and of its greatest y with NaN left out.
    /// </remarks>
    [Fact]
    public async Task Passes_EqualTheBruteForceForAnyParts()
    {
        var random = new Random(798);
        string[] names = [.. Enumerable.Range(0, Categories).Select(c => $"k{c}")];
        var x = Column.Categorical(Enumerable.Range(0, Rows).Select(i => i % 17 == 0 ? null : names[random.Next(Categories)]).ToArray(), names);
        var values = Enumerable.Range(0, Rows).Select(i => i % 13 == 0 ? double.NaN : Math.Round((random.NextDouble() * 40) - 20) / 2).ToArray();
        using var y = Column.Wrap(values);
        var expected = Reference(x, values);
        using var pool = new PlotWorkerPool(3);
        foreach (int? parts in (int?[])[1, 2, 3, 8, null])
        {
            var extremes = pool.StartCategoryExtremes(x, y, new RowRange(0, Rows), parts);
            var cells = pool.StartCategoryCells(x, y, new RowRange(0, Rows), parts);
            await extremes.Completion;
            await cells.Completion;
            Assert.Equal(expected.Min, extremes.Min);
            Assert.Equal(expected.Max, extremes.Max);
            Assert.Equal(expected.MinRow, extremes.MinRow);
            Assert.Equal(expected.MaxRow, extremes.MaxRow);
            Assert.Equal(expected.FirstRow, cells.FirstRow);
            Assert.Equal(expected.LastRow, cells.LastRow);
            Assert.Equal(expected.MinRow, cells.MinRow);
            Assert.Equal(expected.MaxRow, cells.MaxRow);
            Assert.Equal(expected.First, cells.First);
            Assert.Equal(expected.Last, cells.Last);
            Assert.Equal(expected.Min, cells.Min);
            Assert.Equal(expected.Max, cells.Max);
        }
    }

    /// <summary>
    /// Whatever the number of parts, the vertical rule's count of each category's rows in a run equals the count of the names
    /// given (Issue #798 Decision 12).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - 3 × 2^20 + 5 seeded rows (4 chunks) over 7 named categories, a null name every 17th row; a run of rows 700,001 up to
    ///   2,200,000, which starts and ends inside a chunk.
    ///
    /// Steps:
    /// - Count with 1, 2, 3, and 8 parts and with the design's number, over the whole column and over the run; count the
    ///   names the column was made from in the same rows, by name.
    ///
    /// Expected:
    /// - Each count equals the names' count: rows with no name count for no category, and rows outside the run for none.
    /// </remarks>
    [Fact]
    public async Task Counts_EqualTheNamesCountedForAnyParts()
    {
        var random = new Random(818);
        string[] names = [.. Enumerable.Range(0, Categories).Select(c => $"k{c}")];
        var given = Enumerable.Range(0, Rows).Select(i => i % 17 == 0 ? null : names[random.Next(Categories)]).ToArray();
        var x = Column.Categorical(given, names);
        using var pool = new PlotWorkerPool(3);
        foreach (var rows in (RowRange[])[new RowRange(0, Rows), new RowRange(700_001, 2_200_000)])
        {
            var expected = names
                .Select(name => (long)given.Skip((int)rows.Start).Take((int)(rows.EndIn(Rows) - rows.Start)).Count(g => g == name))
                .ToArray();
            foreach (int? parts in (int?[])[1, 2, 3, 8, null])
            {
                var counts = pool.StartCategoryCounts(x, rows, parts);
                await counts.Completion;
                Assert.Equal(expected, counts.Counts);
            }
        }
    }

    /// <summary>
    /// The vertical rule's count is in parts up to the categories whose parts of every worker fit in 32 MiB, and in the shared
    /// counts from one more, and both equal the count of the names given (Issue #798 Decisions 15 and 16).
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - A pool of 15 workers, so that the parts of 279,620 categories take 15 × 279,620 × 8 = 33,554,400 B, under
    ///   33,554,432 B, and those of 279,621 take 33,554,520 B, over.
    /// - 3 × 2^20 + 5 seeded rows (4 chunks) over each number of named categories, a null name every 17th row.
    ///
    /// Steps:
    /// - Count with the design's choice over the whole column, for 279,620 and 279,621 categories; count the names the
    ///   column was made from, by name.
    ///
    /// Expected:
    /// - 279,620 categories count in parts and 279,621 in the shared counts; each count equals the names' count.
    /// </remarks>
    [Fact]
    public async Task Counts_SwitchToTheSharedCountsAboveTheirBytesAndEqualTheNames()
    {
        using var pool = new PlotWorkerPool(15);
        foreach (var (categories, shared) in new[] { (279_620, false), (279_621, true) })
        {
            Assert.Equal(shared, CategoryCountsWork.SharesCounts(15, categories));
            var random = new Random(categories);
            string[] names = [.. Enumerable.Range(0, categories).Select(c => $"k{c:D7}")];
            var given = Enumerable.Range(0, Rows).Select(i => i % 17 == 0 ? null : names[random.Next(categories)]).ToArray();
            var x = Column.Categorical(given, names);
            var expected = new long[categories];
            var index = names.Select((name, c) => (name, c)).ToDictionary(p => p.name, p => p.c);
            foreach (var name in given)
            {
                if (name is not null)
                {
                    expected[index[name]]++;
                }
            }

            var counts = pool.StartCategoryCounts(x, new RowRange(0, Rows));
            await counts.Completion;
            Assert.Equal(shared, counts.Shared);
            Assert.Equal(expected, counts.Counts);
        }
    }

    /// <summary>
    /// Joining parts keeps the earlier row of equal extremes, the earliest first row and the latest last row, in either order
    /// of the parts: a pass's result does not depend on which part took which chunk.
    /// </summary>
    /// <remarks>
    /// Preconditions:
    /// - Two parts over 3 categories. Category 0: equal least and greatest values in both parts, at rows that interleave
    ///   (part A rows 10 to 15, part B rows 3 to 20). Category 1: only NaN rows, in part A. Category 2: no row in either part.
    ///
    /// Steps:
    /// - Join the extremes' parts and the cells' parts in the order A, B and in the order B, A.
    ///
    /// Expected:
    /// - Both orders give the same result: category 0's least at row 5 and greatest at row 14 (the earlier of the equal
    ///   values), its first row 3 with its y and its last row 20 with its y; category 1's first and last rows 30 and 31 with
    ///   NaN and no least or greatest; category 2 empty.
    /// </remarks>
    [Fact]
    public void Merge_KeepsTheEarlierRowOfEqualExtremesInEitherOrder()
    {
        var empty = CategoryCells.Cell.Empty;
        CategoryCells.Cell[] a =
        [
            new()
            {
                FirstRow = 10,
                LastRow = 15,
                MinRow = 11,
                MaxRow = 14,
                First = 2,
                Last = 4,
                Min = 1,
                Max = 5,
            },
            new()
            {
                FirstRow = 30,
                LastRow = 31,
                MinRow = -1,
                MaxRow = -1,
                First = double.NaN,
                Last = double.NaN,
                Min = double.NaN,
                Max = double.NaN,
            },
            empty,
        ];
        CategoryCells.Cell[] b =
        [
            new()
            {
                FirstRow = 3,
                LastRow = 20,
                MinRow = 5,
                MaxRow = 19,
                First = 7,
                Last = 8,
                Min = 1,
                Max = 5,
            },
            empty,
            empty,
        ];
        foreach (var (first, second) in new[] { (a, b), (b, a) })
        {
            var cells = new CategoryCells(3, 0);
            cells.Merge(first);
            cells.Merge(second);
            Assert.Equal((long[])[3, 30, -1], cells.FirstRow);
            Assert.Equal((long[])[20, 31, -1], cells.LastRow);
            Assert.Equal((long[])[5, -1, -1], cells.MinRow);
            Assert.Equal((long[])[14, -1, -1], cells.MaxRow);
            Assert.Equal((double[])[7, double.NaN, double.NaN], cells.First);
            Assert.Equal((double[])[8, double.NaN, double.NaN], cells.Last);
            Assert.Equal((double[])[1, double.NaN, double.NaN], cells.Min);
            Assert.Equal((double[])[5, double.NaN, double.NaN], cells.Max);

            var extremes = new CategoryExtremes(3, 0);
            extremes.Merge(Extremes(first));
            extremes.Merge(Extremes(second));
            Assert.Equal((long[])[5, -1, -1], extremes.MinRow);
            Assert.Equal((long[])[14, -1, -1], extremes.MaxRow);
            Assert.Equal((double[])[1, double.NaN, double.NaN], extremes.Min);
            Assert.Equal((double[])[5, double.NaN, double.NaN], extremes.Max);
        }
    }

    // The extremes' part of the same rows: the least and the greatest with their rows.
    private static CategoryExtremes.Cell[] Extremes(CategoryCells.Cell[] cells) =>
        [
            .. cells.Select(cell => new CategoryExtremes.Cell
            {
                Min = cell.Min,
                Max = cell.Max,
                MinRow = cell.MinRow,
                MaxRow = cell.MaxRow,
            }),
        ];

    // One pass over the rows in order: the first row stays, the last moves, and a strict comparison keeps the first of equal
    // extremes.
    private static CategoryCells Reference(CategoricalColumn x, double[] values)
    {
        var cells = new CategoryCells(x.CategoryCount, 0);
        for (var i = 0; i < values.Length; i++)
        {
            var c = x.GetCode(i);
            if (c < 0)
            {
                continue;
            }

            if (cells.FirstRow[c] < 0)
            {
                (cells.FirstRow[c], cells.First[c]) = (i, values[i]);
            }

            (cells.LastRow[c], cells.Last[c]) = (i, values[i]);
            if (double.IsNaN(values[i]))
            {
                continue;
            }

            if (cells.MinRow[c] < 0 || values[i] < cells.Min[c])
            {
                (cells.MinRow[c], cells.Min[c]) = (i, values[i]);
            }

            if (cells.MaxRow[c] < 0 || values[i] > cells.Max[c])
            {
                (cells.MaxRow[c], cells.Max[c]) = (i, values[i]);
            }
        }

        return cells;
    }
}
