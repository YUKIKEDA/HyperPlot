namespace HyperPlot;

/// <summary>The element type of a column's stored values, for a reader that has the column without its type.</summary>
internal enum StoredKind
{
    /// <summary>The column stores no numbers: a uniform column or a column of categories.</summary>
    None,

    /// <summary><see cref="byte"/>.</summary>
    Byte,

    /// <summary><see cref="int"/>.</summary>
    Int32,

    /// <summary><see cref="long"/>.</summary>
    Int64,

    /// <summary><see cref="float"/>.</summary>
    Single,

    /// <summary><see cref="double"/>.</summary>
    Double,
}
