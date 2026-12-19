using System.Runtime.InteropServices;

namespace HyperPlot;

/// <summary>
/// A part of a categories' worker pass (design §5.5.3 "なめ方", Issue #798 Decisions 1, 7, and 12): one value of
/// <typeparamref name="T"/> a cell in native memory whose start is aligned to 64 B, so that a cell of 8, 32, or 64 B lies in
/// one cache line. The pass that makes it frees it; one thread at a time reads or writes it.
/// </summary>
/// <typeparam name="T">The cell: 8, 32, or 64 B, so that no cell crosses a cache line.</typeparam>
internal sealed unsafe class AlignedCells<T> : IDisposable
    where T : unmanaged
{
    /// <summary>The bytes the start of the cells is aligned to: a cache line.</summary>
    internal const int Alignment = 64;

    private readonly int _length;
    private nint _pointer;

    /// <summary>Initializes a new instance of the <see cref="AlignedCells{T}"/> class: <paramref name="length"/> cells, each set to <paramref name="empty"/>.</summary>
    /// <param name="length">The number of cells: 0 or more.</param>
    /// <param name="empty">The value every cell starts with.</param>
    public AlignedCells(int length, T empty)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        _length = length;
        _pointer = (nint)NativeMemory.AlignedAlloc((nuint)Math.Max(length, 1) * (nuint)sizeof(T), Alignment);
        Span.Fill(empty);
    }

    /// <summary>Gets the address of the first cell: a multiple of <see cref="Alignment"/>.</summary>
    internal nint Address => _pointer;

    /// <summary>Gets the cells.</summary>
    /// <exception cref="ObjectDisposedException">The cells were freed.</exception>
    public Span<T> Span
    {
        get
        {
            ObjectDisposedException.ThrowIf(_pointer == 0, this);

            // The block holds _length cells (at least 1 was allocated) and lives until Dispose, which the pass that owns the
            // cells calls after every reader is done.
            return new Span<T>((void*)_pointer, _length);
        }
    }

    /// <summary>Frees the cells, once.</summary>
    public void Dispose()
    {
        var pointer = Interlocked.Exchange(ref _pointer, 0);
        if (pointer != 0)
        {
            NativeMemory.AlignedFree((void*)pointer);
        }
    }
}
